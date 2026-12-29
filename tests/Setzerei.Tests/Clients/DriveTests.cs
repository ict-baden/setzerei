// SPDX-License-Identifier: MIT
using System.Net;
using System.Text;
using System.Xml.Linq;
using Setzerei.Core;
using Setzerei.Core.Clients;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.Approval;
using Setzerei.Tests.Library;
using static Setzerei.Tests.Clients.Drive;

namespace Setzerei.Tests.Clients;

/// <summary>Was über das Netzlaufwerk in der Ablage ankommt, mit den Abläufen gängiger Programme und Betriebssysteme.</summary>
public sealed class DriveTests
{
    // ---- Lesen und Anmelden ----

    [DbTheory]
    public async Task The_drive_shows_the_library_with_the_properties_clients_ask_for(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Versand/Größe & Maß.plakette", Samples.Template());
        await server.FolderAsync("Leer");
        var (drive, _) = await ConnectAsync(server);

        var root = Responses(await drive.SendAsync("PROPFIND", "/", null, ("Depth", "1")).Ok(HttpStatusCode.MultiStatus));
        Assert.Equal(["/dav/", "/dav/Leer/", "/dav/Versand/"], root.Select(Href));
        Assert.NotNull(Property(root[1], D + "resourcetype")!.Element(D + "collection"));
        Assert.Null(Property(root[1], D + "getcontentlength"));

        var asked = $"""<?xml version="1.0"?><a:propfind xmlns:a="DAV:" xmlns:z="http://example.com/x"><a:prop><a:getcontentlength/><a:getlastmodified/><a:creationdate/><a:resourcetype/><a:getetag/><a:supportedlock/><z:unknown/></a:prop></a:propfind>""";
        var answer = await drive.SendAsync("PROPFIND", "/Versand", asked, ("Depth", "1")).Ok(HttpStatusCode.MultiStatus);
        Assert.StartsWith("application/xml", answer.Headers["Content-Type"], StringComparison.Ordinal);
        var file = Responses(answer)[1];
        Assert.Equal("/dav/Versand/Gr%C3%B6%C3%9Fe%20%26%20Ma%C3%9F.plakette", Href(file));
        Assert.Equal(Samples.Template().Length.ToString(System.Globalization.CultureInfo.InvariantCulture), Property(file, D + "getcontentlength")!.Value);
        Assert.EndsWith("GMT", Property(file, D + "getlastmodified")!.Value, StringComparison.Ordinal);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", Property(file, D + "creationdate")!.Value);
        Assert.Empty(Property(file, D + "resourcetype")!.Elements());
        Assert.NotNull(Property(file, D + "supportedlock")!.Descendants(D + "exclusive").Single());
        Assert.Contains("404", file.Elements(D + "propstat").Single(p => p.Descendants(XName.Get("unknown", "http://example.com/x")).Any()).Element(D + "status")!.Value, StringComparison.Ordinal);

        var names = Responses(await drive.SendAsync("PROPFIND", "/Versand/", """<propfind xmlns="DAV:"><propname/></propfind>""", ("Depth", "0")).Ok(HttpStatusCode.MultiStatus));
        Assert.Equal("", Property(Assert.Single(names), D + "displayname")!.Value);

        var content = await drive.SendAsync("GET", Href(file)["/dav".Length..]).Ok(HttpStatusCode.OK);
        Assert.Equal(Encoding.UTF8.GetString(Samples.Template()), content.Text);
        Assert.Equal(("attachment", Property(file, D + "getetag")!.Value, "bytes"), (content.Headers["Content-Disposition"], content.Headers["ETag"], content.Headers["Accept-Ranges"]));
        Assert.Equal(HttpStatusCode.NotModified, (await drive.SendAsync("GET", "/Versand/größe & maß.plakette", null, ("If-None-Match", content.Headers["ETag"]))).Status); // Groß- und Kleinschreibung zählt nicht
        var part = await drive.SendAsync("GET", Href(file)["/dav".Length..], null, ("Range", "bytes=0-3"));
        Assert.Equal((HttpStatusCode.PartialContent, content.Text[..4]), (part.Status, part.Text));
        var head = await drive.SendAsync("HEAD", Href(file)["/dav".Length..]).Ok(HttpStatusCode.OK);
        Assert.Equal(("", content.Headers["ETag"]), (head.Text, head.Headers["ETag"]));

        var endless = await drive.SendAsync("PROPFIND", "/", null, ("Depth", "infinity"));
        Assert.Equal(HttpStatusCode.Forbidden, endless.Status);
        Assert.Contains("propfind-finite-depth", endless.Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await drive.SendAsync("PROPFIND", "/Versand/fehlt.plakette", null, ("Depth", "0"))).Status);
    }

    [Fact]
    public async Task Only_a_device_key_opens_the_drive()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var (drive, access) = await ConnectAsync(server);
        var anonymous = server.Anonymous();

        // Programme fragen erst ohne Anmeldung, was der Server kann. Windows fängt dabei an der Wurzel an.
        foreach (var path in new[] { "~/dav/", "~/dav", "~/" })
        {
            var options = await anonymous.SendAsync(HttpMethod.Options, path).Ok(HttpStatusCode.OK);
            Assert.Equal(("1, 2", "DAV"), (options.Headers["DAV"], options.Headers["MS-Author-Via"]));
            Assert.Contains("PROPFIND", options.Headers["Allow"], StringComparison.Ordinal);
        }
        var challenge = await anonymous.SendAsync(new HttpMethod("PROPFIND"), "~/dav/");
        Assert.Equal((HttpStatusCode.Unauthorized, "Basic realm=\"Setzerei\", charset=\"UTF-8\""), (challenge.Status, challenge.Headers["WWW-Authenticate"]));
        Assert.Equal(["/", "/dav/"], Responses(await drive.SendAsync("PROPFIND", "//", null, ("Depth", "1")).Ok()).Select(Href));

        // Weder Kontokennwort noch Sitzung des Browsers noch der Schlüssel eines anderen.
        async Task RefusedAsync(string authorization) => Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(new HttpMethod("PROPFIND"), "~/dav/", null, ("Authorization", authorization))).Status);
        await RefusedAsync(Basic(drive.UserName, SetzereiFixture.Password));
        await RefusedAsync(Basic(SetzereiFixture.AdminName, drive.Key));
        await RefusedAsync("Basic ???");
        await RefusedAsync("Bearer " + drive.Key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await (await server.SignInAsync(drive.UserName)).SendAsync(new HttpMethod("PROPFIND"), "~/dav/")).Status);

        // Windows stellt den Rechnernamen voran, und abgetippt wird ohne Bindestriche und klein.
        drive.Authorization = Basic($@"BUERO\{drive.UserName.ToUpperInvariant()}", drive.Key.Replace("-", " ", StringComparison.Ordinal).ToLowerInvariant());
        await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0")).Ok();

        // Der Schlüssel öffnet nur das Netzlaufwerk.
        anonymous.Bearer = drive.Key;
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/me")).Status);

        var key = Assert.Single(await server.Get<DeviceKeyService>().OfUserAsync(access, access.Actor.UserId!));
        Assert.NotNull(key.LastUsedAt);
        await server.Get<DeviceKeyService>().RevokeAsync(access, key.Id, ownOnly: true);
        Assert.Equal(HttpStatusCode.Unauthorized, (await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0"))).Status);
    }

    [Fact]
    public async Task Browsers_and_unencrypted_connections_stay_outside()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var (drive, _) = await ConnectAsync(server);
        var visitor = await server.Anonymous().SendAsync(HttpMethod.Get, "~/dav/Versand/", null, ("Sec-Fetch-Mode", "navigate"));
        Assert.Equal((HttpStatusCode.Redirect, "/#/verbinden"), (visitor.Status, visitor.Headers["Location"]));
        var foreign = await server.Anonymous().SendAsync(new HttpMethod("PROPFIND"), "~/dav/", null, ("Sec-Fetch-Mode", "cors"));
        Assert.Equal(HttpStatusCode.Forbidden, foreign.Status);
        Assert.DoesNotContain("WWW-Authenticate", foreign.Headers.Keys);

        // Übers Netz ohne TLS wird gar nicht erst nach dem Kennwort gefragt.
        var remote = await server.Anonymous("10.1.2.3").SendAsync(new HttpMethod("PROPFIND"), "~/dav/");
        remote.Is(ClientErrors.Insecure);
        Assert.DoesNotContain("WWW-Authenticate", remote.Headers.Keys);

        await server.ChangeAsync<DriveSettings>(s => s with { Enabled = false });
        var off = await drive.SendAsync("OPTIONS", "/");
        Assert.Equal(HttpStatusCode.NotFound, off.Status);
        Assert.DoesNotContain("DAV", off.Headers.Keys);
        Assert.DoesNotContain("DAV", (await drive.SendAsync("OPTIONS", "//")).Headers.Keys);
    }

    [Fact]
    public async Task Wrong_keys_are_throttled()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var (drive, _) = await ConnectAsync(server);
        drive.Authorization = Basic(drive.UserName, "AAAAA-BBBBB-CCCCC-DDDDD-EEEEE");
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 200 && !statuses.Contains(HttpStatusCode.TooManyRequests); i++) statuses.Add((await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0"))).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }

    // ---- Speichern ----

    [DbTheory]
    public async Task Plakette_saves_by_renaming_a_temporary_file_over_the_template(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("Versand/Paket.plakette", Samples.Template("Eins"));
        var (drive, access) = await ConnectAsync(server);

        var temporary = $"/Versand/Paket.plakette.plakette.{Guid.NewGuid():N}.tmp";
        await drive.PutAsync(temporary, Samples.Template("Zwei")).Ok(HttpStatusCode.Created);
        Assert.Equal(2, (await drive.NamesAsync("/Versand")).Count);
        Assert.Equal(1, (await server.Files().ListAsync(server.System, new ListQuery(), new FileScope(null, true, false))).Total); // in der Ablage ist davon nichts zu sehen
        await drive.MoveAsync(temporary, "/Versand/Paket.plakette").Ok(HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.NotFound, (await drive.SendAsync("DELETE", temporary)).Status);

        Assert.Equal(["Paket.plakette"], await drive.NamesAsync("/Versand"));
        var revisions = await server.Files().RevisionsAsync(server.System, file.Id);
        Assert.Equal([(RevisionOrigin.Saved, "Werkstatt-PC"), (RevisionOrigin.Uploaded, null)], revisions.Select(r => (r.Origin, r.Source)));
        Assert.Equal(access.Actor.Id, revisions[0].CreatedBy!.Id);
        Assert.Equal(Encoding.UTF8.GetString(Samples.Template("Zwei")), (await drive.SendAsync("GET", "/Versand/Paket.plakette")).Text);
    }

    [DbTheory]
    public async Task Saving_again_and_again_becomes_one_revision(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("Paket.plakette", Samples.Template("Null"));
        var (drive, access) = await ConnectAsync(server);
        async Task SaveAsync(string text, Drive? other = null) => await (other ?? drive).PutAsync("/Paket.plakette", Samples.Template(text)).Ok(HttpStatusCode.NoContent);
        async Task<IReadOnlyList<RevisionItem>> RevisionsAsync() => await server.Files().RevisionsAsync(server.System, file.Id);

        await SaveAsync("Eins");
        await SaveAsync("Zwei");
        await SaveAsync("Zwei"); // gleicher Inhalt zählt nicht
        await SaveAsync("Drei");
        var revisions = await RevisionsAsync();
        Assert.Equal(2, revisions.Count);
        Assert.Equal((3, "1.1"), (revisions[0].Saves, revisions[0].Number));
        Assert.Equal(4, (await server.Files().HistoryAsync(server.System, file.Id, 100)).Count); // im Verlauf steht trotzdem jedes Speichern

        // Die Zeit zählt ab dem ersten Speichern, nicht ab dem letzten.
        server.Time.Advance(TimeSpan.FromMinutes(6));
        await SaveAsync("Vier");
        Assert.Equal(2, (await RevisionsAsync()).Count);
        server.Time.Advance(TimeSpan.FromMinutes(6));
        await SaveAsync("Fünf");
        Assert.Equal(3, (await RevisionsAsync()).Count);

        // Ein anderes Gerät, eine andere Person oder eine Fassung aus dem Browser beginnt neu.
        await SaveAsync("Sechs", await OfAsync(server, drive.UserName, access, "Notebook"));
        Assert.Equal(4, (await RevisionsAsync()).Count);
        await SaveAsync("Sieben", (await ConnectAsync(server)).Drive);
        Assert.Equal(5, (await RevisionsAsync()).Count);
        await server.Files().SaveAsync(access, file.Id, Samples.Template("Acht"), null, null);
        await SaveAsync("Neun");
        Assert.Equal(7, (await RevisionsAsync()).Count);

        await server.ChangeAsync<DriveSettings>(s => s with { MergeMinutes = 0 });
        await SaveAsync("Zehn");
        await SaveAsync("Elf");
        Assert.Equal(9, (await RevisionsAsync()).Count);
    }

    [DbTheory]
    public async Task Office_style_saving_keeps_the_history(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("Daten/Artikel.csv", Samples.Text("a;b"));
        var (drive, _) = await ConnectAsync(server);

        // Sperrdatei, neue Fassung unter Zufallsnamen, alte beiseite, neue an ihre Stelle, alte weg.
        await drive.PutAsync("/Daten/~$tikel.csv", Samples.Text("wer")).Ok(HttpStatusCode.Created);
        await drive.PutAsync("/Daten/5F3A9C10", Samples.Text("a;b;c")).Ok(HttpStatusCode.Created);
        await drive.MoveAsync("/Daten/Artikel.csv", "/Daten/7B21D4EE.tmp", overwrite: false).Ok(HttpStatusCode.Created);
        Assert.Equal(["5F3A9C10", "7B21D4EE.tmp", "~$tikel.csv"], (await drive.NamesAsync("/Daten")).Order(StringComparer.Ordinal));
        Assert.Equal("Artikel.csv", (await server.Files().GetAsync(server.System, file.Id)).Name); // alle anderen sehen sie die ganze Zeit
        await drive.MoveAsync("/Daten/5F3A9C10", "/Daten/Artikel.csv", overwrite: false).Ok(HttpStatusCode.Created);
        await drive.SendAsync("DELETE", "/Daten/7B21D4EE.tmp").Ok(HttpStatusCode.NoContent);
        await drive.SendAsync("DELETE", "/Daten/~$tikel.csv").Ok(HttpStatusCode.NoContent);

        Assert.Equal(["Artikel.csv"], await drive.NamesAsync("/Daten"));
        Assert.Equal("a;b;c", (await drive.SendAsync("GET", "/Daten/Artikel.csv")).Text);
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, file.Id)).Count);
        Assert.Equal(0, (await server.Get<TrashService>().ListAsync(server.System, new ListQuery())).Total);
    }

    [DbTheory]
    public async Task Deleting_and_writing_anew_continues_the_history(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("Liste.csv", Samples.Text("1"));
        var (drive, _) = await ConnectAsync(server);
        await drive.SendAsync("DELETE", "/Liste.csv").Ok(HttpStatusCode.NoContent);
        Assert.Equal(1, (await server.Get<TrashService>().ListAsync(server.System, new ListQuery())).Total);
        await drive.PutAsync("/Liste.csv", Samples.Text("2")).Ok(HttpStatusCode.Created);
        Assert.Equal(["1.1", "1.0"], (await server.Files().RevisionsAsync(server.System, file.Id)).Select(r => r.Number));

        // Nach einer Weile ist es eine neue Datei, und die alte bleibt im Papierkorb.
        await drive.SendAsync("DELETE", "/Liste.csv").Ok();
        server.Time.Advance(TimeSpan.FromMinutes(20));
        await drive.PutAsync("/Liste.csv", Samples.Text("3")).Ok(HttpStatusCode.Created);
        Assert.NotEqual(file.Id, (await server.Files().FindAsync(server.System, "Liste.csv")).Id);
        Assert.Equal(1, (await server.Get<TrashService>().ListAsync(server.System, new ListQuery())).Total);
    }

    [Fact]
    public async Task Without_the_right_to_delete_a_program_can_still_save_but_not_delete()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var file = await server.PutAsync("Liste.csv", Samples.Text("1"));
        var (drive, _) = await ConnectAsync(server, [FolderRight.See, FolderRight.Read, FolderRight.ReadDrafts, FolderRight.Write]);
        await drive.SendAsync("DELETE", "/Liste.csv").Fails(CommonErrors.Forbidden);
        await drive.PutAsync("/Liste.csv.tmp", Samples.Text("2")).Ok();
        await drive.SendAsync("DELETE", "/Liste.csv").Ok(HttpStatusCode.NoContent);
        Assert.Equal(["Liste.csv.tmp"], await drive.NamesAsync("/"));
        await drive.MoveAsync("/Liste.csv.tmp", "/Liste.csv").Ok(HttpStatusCode.Created);
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, file.Id)).Count);

        // Bricht das Programm dazwischen ab, ist die Datei nach kurzer Zeit wieder da.
        await drive.PutAsync("/Liste.csv.tmp", Samples.Text("3")).Ok();
        await drive.SendAsync("DELETE", "/Liste.csv").Ok();
        server.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.Contains("Liste.csv", await drive.NamesAsync("/"));
    }

    [DbTheory]
    public async Task Windows_creates_an_empty_file_locks_it_and_fills_it(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.FolderAsync("Versand");
        var (drive, access) = await ConnectAsync(server);
        (string, string)[] windows = [("User-Agent", "Microsoft-WebDAV-MiniRedir/10.0.26100"), ("Translate", "f")];
        const string path = "/Versand/Neu.plakette";
        await drive.PutAsync(path, [], windows).Ok(HttpStatusCode.Created);
        Assert.Equal(["Neu.plakette"], await drive.NamesAsync("/Versand"));
        Assert.Equal(0, (await server.Files().ListAsync(server.System, new ListQuery(), new FileScope(null, true, false))).Total);
        var token = await drive.LockAsync(path);
        const string times = """
            <?xml version="1.0" encoding="utf-8" ?><D:propertyupdate xmlns:D="DAV:" xmlns:Z="urn:schemas-microsoft-com:"><D:set><D:prop>
            <Z:Win32CreationTime>Mon, 05 Jan 2026 08:00:00 GMT</Z:Win32CreationTime><Z:Win32FileAttributes>00000020</Z:Win32FileAttributes></D:prop></D:set></D:propertyupdate>
            """;
        await drive.SendAsync("PROPPATCH", path, times, [("If", $"(<{token}>)"), .. windows]).Ok(HttpStatusCode.MultiStatus);
        await drive.SendAsync("HEAD", path, null, windows).Ok();
        await drive.PutAsync(path, Samples.Template("Neu"), [("If", $"(<{token}>)"), .. windows]).Ok();
        var patched = await drive.SendAsync("PROPPATCH", path, times, [("If", $"(<{token}>)"), .. windows]).Ok(HttpStatusCode.MultiStatus);
        Assert.Contains("200 OK", patched.Text, StringComparison.Ordinal);
        var file = await server.Files().FindAsync(server.System, "Versand/Neu.plakette");
        Assert.Equal(access.Actor.Id, file.CheckedOut!.By!.Id);
        await drive.UnlockAsync(path, token).Ok(HttpStatusCode.NoContent);
        Assert.Null((await server.Files().GetAsync(server.System, file.Id)).CheckedOut);
        Assert.Single(await server.Files().RevisionsAsync(server.System, file.Id));
        Assert.Equal(["Neu.plakette"], await drive.NamesAsync("/Versand"));
    }

    [Fact]
    public async Task Finder_writes_its_side_files_and_chunked_content()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.FolderAsync("Bilder");
        var (drive, _) = await ConnectAsync(server);
        // Finder legt die Datei an, sperrt, schreibt den Inhalt stückweise und dazu seine Begleitdatei. Umlaute kommen zerlegt.
        var name = "/Bilder/Ma\u0308rz.png";
        await drive.PutAsync(name, []).Ok(HttpStatusCode.Created);
        var token = await drive.LockAsync(name, owner: "<D:href>http://www.apple.com/webdav_fs/</D:href>");
        var chunked = new StreamContent(new MemoryStream(Samples.Png()));
        var answer = await server.Anonymous().SendAsync(HttpMethod.Put, "~/dav" + name, chunked, ("Authorization", drive.Authorization), ("If", $"(<{token}>)"), ("Transfer-Encoding", "chunked"), ("X-Expected-Entity-Length", "100"));
        answer.IsOk();
        await drive.PutAsync("/Bilder/._Ma\u0308rz.png", Samples.Text("Begleitdaten")).Ok(HttpStatusCode.Created);
        await drive.PutAsync("/Bilder/.DS_Store", Samples.Text("Ansicht")).Ok(HttpStatusCode.Created);
        await drive.UnlockAsync(name, token).Ok(HttpStatusCode.NoContent);
        var files = await server.Files().ListAsync(server.System, new ListQuery(), new FileScope(null, true, false));
        Assert.Equal("M\u00e4rz.png", Assert.Single(files.Items).Name);
        Assert.Contains(".DS_Store", await drive.NamesAsync("/Bilder"));

        // Sicheres Speichern über einen Hilfsordner
        await drive.SendAsync("MKCOL", "/Bilder/M\u00e4rz.png.sb-1a2b3c4d-AbCdEf").Ok(HttpStatusCode.Created);
        await drive.PutAsync("/Bilder/M\u00e4rz.png.sb-1a2b3c4d-AbCdEf/M\u00e4rz.png", Samples.Png(SkiaSharp.SKColors.Red)).Ok(HttpStatusCode.Created);
        await drive.MoveAsync("/Bilder/M%C3%A4rz.png.sb-1a2b3c4d-AbCdEf/M%C3%A4rz.png", "/Bilder/M%C3%A4rz.png").Ok(HttpStatusCode.NoContent);
        await drive.SendAsync("DELETE", "/Bilder/M\u00e4rz.png.sb-1a2b3c4d-AbCdEf").Ok(HttpStatusCode.NoContent);
        Assert.DoesNotContain((await server.Folders().TreeAsync(server.System)).Items, f => f.Name.Contains("sb-", StringComparison.Ordinal));
        Assert.Equal(1, (await server.Files().ListAsync(server.System, new ListQuery(), new FileScope(null, true, false))).Total);

        // Von selbst verschwindet, was liegen bleibt.
        server.Time.Advance(TimeSpan.FromHours(25));
        await server.RunAsync("clients.drive");
        Assert.Equal(["M\u00e4rz.png"], await drive.NamesAsync("/Bilder"));
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM clients_scratch")));
    }

    [Fact]
    public async Task Linux_clients_lock_unmapped_names_and_leave_side_files_to_the_drive()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var (drive, _) = await ConnectAsync(server);
        // davfs2: sperrt den Namen, bevor es die Datei gibt, und schreibt beim Schließen.
        var token = await drive.LockAsync("/neu.csv", HttpStatusCode.Created);
        await drive.PutAsync("/neu.csv", Samples.Text("1"), ("If", $"<http://localhost/dav/neu.csv> (<{token}>)")).Ok();
        await drive.PutAsync("/neu.csv", Samples.Text("2"), ("If", $"<http://localhost/dav/neu.csv> (<{token}>)")).Ok();
        await drive.UnlockAsync("/neu.csv", token).Ok();
        Assert.Equal("2", (await drive.SendAsync("GET", "/neu.csv")).Text);
        // vi prüft den Ordner, legt eine Auslagerungsdatei an und die Sicherung mit Tilde.
        await drive.PutAsync("/4913", []).Ok();
        await drive.SendAsync("DELETE", "/4913").Ok();
        await drive.PutAsync("/.neu.csv.swp", Samples.Text("x")).Ok();
        await drive.MoveAsync("/neu.csv", "/neu.csv~").Ok(HttpStatusCode.Created);
        await drive.PutAsync("/neu.csv", Samples.Text("3")).Ok(HttpStatusCode.Created);
        await drive.SendAsync("DELETE", "/neu.csv~").Ok();
        // Dateimanager unter Linux schreiben daneben und benennen um.
        await drive.PutAsync("/.goutputstream-AB12CD", Samples.Text("4")).Ok();
        await drive.MoveAsync("/.goutputstream-AB12CD", "/neu.csv").Ok(HttpStatusCode.NoContent);
        await drive.PutAsync("/neu.csv.part", Samples.Text("5")).Ok();
        await drive.MoveAsync("/neu.csv.part", "/neu.csv").Ok(HttpStatusCode.NoContent);
        var file = Assert.Single((await server.Files().ListAsync(server.System, new ListQuery(), new FileScope(null, true, false))).Items);
        Assert.Equal("5", (await drive.SendAsync("GET", "/neu.csv")).Text);
        Assert.Single(await server.Files().RevisionsAsync(server.System, file.Id)); // alles in einem Zug
    }

    // ---- Sperren ----

    [DbTheory]
    public async Task A_lock_is_a_check_out_and_unlocking_checks_in(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("Paket.plakette", Samples.Template("Eins"));
        var (drive, access) = await ConnectAsync(server);
        var (other, colleague) = await ConnectAsync(server);
        var token = await drive.LockAsync("/Paket.plakette");
        Assert.StartsWith("urn:uuid:", token, StringComparison.Ordinal);
        (await other.PutAsync("/Paket.plakette", Samples.Template("X"))).Is(new ErrorCode(423, ClientErrors.Locked.Code, ClientErrors.Locked.Key));
        await server.Files().CheckOutAsync(colleague, file.Id).Throws(LibraryErrors.CheckedOut); // auch im Browser gesperrt
        Assert.Equal((HttpStatusCode)423, (await drive.PutAsync("/Paket.plakette", Samples.Template("Zwei"))).Status); // auch die eigene Sperre will genannt sein

        await drive.PutAsync("/Paket.plakette", Samples.Template("Zwei"), ("If", $"(<{token}>)")).Ok(HttpStatusCode.NoContent);
        Assert.Contains("Eins", (await other.SendAsync("GET", "/Paket.plakette")).Text, StringComparison.Ordinal); // andere sehen den Zwischenstand noch nicht
        Assert.Contains("Zwei", (await drive.SendAsync("GET", "/Paket.plakette")).Text, StringComparison.Ordinal);
        Assert.Single(await server.Files().RevisionsAsync(server.System, file.Id));

        // Wem sie gehört, steht da; die Kennung sieht nur, wer sie hält.
        XElement Lock(Answer answer) => Property(Responses(answer)[0], D + "lockdiscovery")!.Element(D + "activelock")!;
        Assert.Equal(token, Lock(await drive.SendAsync("PROPFIND", "/Paket.plakette", null, ("Depth", "0"))).Element(D + "locktoken")!.Value);
        Assert.Null(Lock(await other.SendAsync("PROPFIND", "/Paket.plakette", null, ("Depth", "0"))).Element(D + "locktoken"));

        Assert.Equal(HttpStatusCode.Conflict, (await drive.UnlockAsync("/Paket.plakette", "urn:uuid:" + Guid.NewGuid())).Status);
        await drive.UnlockAsync("/Paket.plakette", token).Ok(HttpStatusCode.NoContent);
        Assert.Contains("Zwei", (await other.SendAsync("GET", "/Paket.plakette")).Text, StringComparison.Ordinal);
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, file.Id)).Count);

        // Umgekehrt: Was im Browser ausgecheckt ist, lässt sich nicht sperren, das eigene schon und bleibt es danach.
        await server.Files().CheckOutAsync(access, file.Id);
        Assert.Equal((HttpStatusCode)423, (await other.SendAsync("LOCK", "/Paket.plakette", """<lockinfo xmlns="DAV:"><lockscope><exclusive/></lockscope><locktype><write/></locktype></lockinfo>""")).Status);
        token = await drive.LockAsync("/Paket.plakette");
        await drive.PutAsync("/Paket.plakette", Samples.Template("Drei"), ("If", $"(<{token}>)")).Ok();
        await drive.UnlockAsync("/Paket.plakette", token).Ok();
        Assert.NotNull((await server.Files().GetAsync(access, file.Id)).CheckedOut);
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, file.Id)).Count);
    }

    [DbTheory]
    public async Task A_lock_left_behind_expires_and_its_work_is_checked_in(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("Paket.plakette", Samples.Template("Eins"));
        var (drive, access) = await ConnectAsync(server);
        var token = await drive.LockAsync("/Paket.plakette");
        await drive.PutAsync("/Paket.plakette", Samples.Template("Zwei"), ("If", $"(<{token}>)")).Ok();
        server.Time.Advance(TimeSpan.FromMinutes(9));
        var refreshed = await drive.SendAsync("LOCK", "/Paket.plakette", null, ("If", $"(<{token}>)"), ("Timeout", "Infinite, Second-4100000000")).Ok(HttpStatusCode.OK);
        Assert.Contains("Second-3", refreshed.Text, StringComparison.Ordinal); // höchstens eine Stunde
        server.Time.Advance(TimeSpan.FromMinutes(30));
        await server.RunAsync("clients.drive");
        Assert.NotNull((await server.Files().GetAsync(access, file.Id)).CheckedOut);
        server.Time.Advance(TimeSpan.FromMinutes(31));
        await server.RunAsync("clients.drive");
        Assert.Null((await server.Files().GetAsync(access, file.Id)).CheckedOut);
        Assert.Equal(access.Actor.Id, (await server.Files().RevisionsAsync(server.System, file.Id))[0].CreatedBy!.Id);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.PutAsync("/Paket.plakette", Samples.Template("Drei"), ("If", $"(<{token}>)"))).Status);

        // Löst jemand das Auschecken im Browser, ist auch die Sperre weg.
        token = await drive.LockAsync("/Paket.plakette");
        await server.Files().ReleaseAsync(server.System, file.Id);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.PutAsync("/Paket.plakette", Samples.Template("Vier"), ("If", $"(<{token}>)"))).Status);
        await drive.LockAsync("/Paket.plakette");
    }

    [DbTheory]
    public async Task A_required_comment_is_left_to_the_browser(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.ChangeAsync<LibrarySettings>(s => s with { CommentRequired = true });
        var file = await server.PutAsync("Paket.plakette", Samples.Template("Eins"));
        var (drive, access) = await ConnectAsync(server);
        await drive.PutAsync("/Paket.plakette", Samples.Template("Zwei")).Ok(HttpStatusCode.NoContent);
        await drive.PutAsync("/Paket.plakette", Samples.Template("Drei")).Ok(HttpStatusCode.NoContent);
        Assert.Single(await server.Files().RevisionsAsync(server.System, file.Id));
        var waiting = Assert.Single((await server.Get<ClientService>().StatusAsync(access)).Waiting);
        Assert.Equal((file.Id, false), (waiting.Id, waiting.Open));
        await server.Files().CheckInAsync(access, file.Id, null, "Neue Anschrift");
        Assert.Equal("Neue Anschrift", (await server.Files().RevisionsAsync(server.System, file.Id))[0].Comment);
        await drive.PutAsync("/Ganz neu.plakette", Samples.Template()).Ok(HttpStatusCode.Created); // die erste Fassung braucht keinen

        var token = await drive.LockAsync("/Paket.plakette");
        await drive.PutAsync("/Paket.plakette", Samples.Template("Vier"), ("If", $"(<{token}>)")).Ok();
        await drive.UnlockAsync("/Paket.plakette", token).Ok();
        Assert.Single((await server.Get<ClientService>().StatusAsync(access)).Waiting);
    }

    // ---- Rechte, Prüfung, Freigabe ----

    [Fact]
    public async Task Rights_and_checks_are_those_of_the_library()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var hidden = await server.FolderAsync("Geheim");
        await server.PutAsync("Versand/Paket.plakette", Samples.Template("Eins"));
        await server.PutAsync("Geheim/Plan.plakette", Samples.Template("Eins"));
        var (reader, access) = await ConnectAsync(server, Samples.Reader, exceptions: (hidden, []));
        Assert.Equal(["Versand"], await reader.NamesAsync("/"));
        Assert.Equal(HttpStatusCode.NotFound, (await reader.SendAsync("GET", "/Geheim/Plan.plakette")).Status);
        await reader.PutAsync("/Versand/Paket.plakette", Samples.Template("Zwei")).Fails(CommonErrors.Forbidden);
        await reader.PutAsync("/Versand/~x.tmp", Samples.Text("x")).Fails(CommonErrors.Forbidden);
        await reader.SendAsync("MKCOL", "/Versand/Neu").Fails(CommonErrors.Forbidden);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync("LOCK", "/Versand/Paket.plakette", """<lockinfo xmlns="DAV:"><lockscope><exclusive/></lockscope><locktype><write/></locktype></lockinfo>""")).Status);
        var refused = (await server.Get<ClientService>().StatusAsync(access)).Refusals;
        Assert.Contains(refused, r => r.Path == "Versand/Paket.plakette" && r.Action == "save" && r.Error.Code == CommonErrors.Forbidden.Code);
        Assert.DoesNotContain(refused, r => r.Path.Contains("~x", StringComparison.Ordinal));

        var (editor, own) = await ConnectAsync(server, exceptions: (hidden, []));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await editor.SendAsync("MKCOL", "/Geheim")).Status); // verrät nur, dass der Name vergeben ist
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await editor.PutAsync("/Programm.exe", Samples.Text("MZ"))).Status);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await editor.PutAsync("/Programm.exe", [])).Status);
        await editor.PutAsync("/Kaputt.plakette", Samples.Text("kein JSON")).Fails(LibraryErrors.TemplateInvalid);
        Assert.Equal(HttpStatusCode.Conflict, (await editor.PutAsync("/gibt/es/nicht.csv", Samples.Text("x"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PutAsync("/Versand/Paket.plakette", Samples.Text("x"), ("Content-Range", "bytes 0-0/1"))).Status);
        Assert.Equal(["/Kaputt.plakette", "/Programm.exe"], (await server.Get<ClientService>().StatusAsync(own)).Refusals.Select(r => "/" + r.Path).Order());
    }

    [DbTheory]
    public async Task Approval_applies_to_the_drive(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var server = bench.Server;
        await bench.FolderAsync("Freigabe");
        var (drive, access) = await ConnectAsync(server);
        await drive.PutAsync("/Freigabe/Paket.plakette", Samples.Template("Eins")).Ok(HttpStatusCode.Created);
        await drive.PutAsync("/Freigabe/Paket.plakette", Samples.Template("Zwei")).Ok();
        var file = (await server.Files().FindAsync(server.System, "Freigabe/Paket.plakette"));
        Assert.Single(await server.Files().RevisionsAsync(server.System, file.Id));

        var (reader, _) = await ConnectAsync(server, Samples.Reader);
        Assert.Empty(await reader.NamesAsync("/Freigabe")); // ein Entwurf

        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        Assert.Equal((HttpStatusCode)423, (await drive.PutAsync("/Freigabe/Paket.plakette", Samples.Template("Drei"))).Status); // wird gerade geprüft
        Assert.Equal((HttpStatusCode)423, (await drive.SendAsync("LOCK", "/Freigabe/Paket.plakette", """<lockinfo xmlns="DAV:"><lockscope><exclusive/></lockscope><locktype><write/></locktype></lockinfo>""")).Status);
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        Assert.Contains("Zwei", (await reader.SendAsync("GET", "/Freigabe/Paket.plakette")).Text, StringComparison.Ordinal);
        await drive.PutAsync("/Freigabe/Paket.plakette", Samples.Template("Vier")).Ok();
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, file.Id)).Count); // eine freigegebene Fassung wird nie ersetzt
        Assert.Contains("Zwei", (await reader.SendAsync("GET", "/Freigabe/Paket.plakette")).Text, StringComparison.Ordinal);
        Assert.Contains("Vier", (await drive.SendAsync("GET", "/Freigabe/Paket.plakette")).Text, StringComparison.Ordinal);
    }

    // ---- Ordner, Kopieren, Eigenschaften, Bedingungen ----

    [DbTheory]
    public async Task Folders_and_files_can_be_created_renamed_moved_and_copied(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("Alt/Paket.plakette", Samples.Template());
        var (drive, _) = await ConnectAsync(server);
        await drive.SendAsync("MKCOL", "/Neuer%20Ordner/").Ok(HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await drive.SendAsync("MKCOL", "/Neuer%20Ordner")).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await drive.SendAsync("MKCOL", "/fehlt/Neu")).Status);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await drive.SendAsync("MKCOL", "/Mit Rumpf", "<x/>")).Status);
        await drive.MoveAsync("/Neuer%20Ordner/", "/Versand/").Ok(HttpStatusCode.Created);
        await drive.MoveAsync("/Alt/Paket.plakette", "/Versand/Paket%20klein.plakette", overwrite: false).Ok(HttpStatusCode.Created);
        await drive.MoveAsync("/Versand/Paket%20klein.plakette", "/Versand/paket%20KLEIN.plakette", overwrite: false).Ok(); // nur die Schreibweise
        Assert.Equal((file.Id, "paket KLEIN.plakette"), ((await server.Files().GetAsync(server.System, file.Id)).Id, (await server.Files().GetAsync(server.System, file.Id)).Name));

        await drive.SendAsync("COPY", "/Versand/paket%20KLEIN.plakette", null, ("Destination", "/dav/Versand/Kopie.plakette")).Ok(HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.SendAsync("COPY", "/Versand/paket%20KLEIN.plakette", null, ("Destination", "/dav/Versand/Kopie.plakette"), ("Overwrite", "F"))).Status);
        await drive.SendAsync("COPY", "/Versand", null, ("Destination", "http://localhost/dav/Archiv"), ("Depth", "infinity")).Ok(HttpStatusCode.Created);
        Assert.Equal(["Kopie.plakette", "paket KLEIN.plakette"], await drive.NamesAsync("/Archiv"));
        await drive.SendAsync("COPY", "/Versand", null, ("Destination", "http://localhost/dav/Leer"), ("Depth", "0")).Ok(HttpStatusCode.Created);
        Assert.Empty(await drive.NamesAsync("/Leer"));
        Assert.Equal(HttpStatusCode.BadGateway, (await drive.SendAsync("COPY", "/Versand", null, ("Destination", "http://anderswo.example/dav/X"))).Status);

        // Ein Ordner ersetzt nichts, und eine Vorlage wird nicht durch Umbenennen zu etwas anderem.
        await drive.MoveAsync("/Leer", "/Archiv").Fails(ClientErrors.NotOnDrive);
        Assert.Equal(HttpStatusCode.Forbidden, (await drive.MoveAsync("/Versand/Kopie.plakette", "/Versand/Kopie.txt")).Status);
        await drive.SendAsync("DELETE", "/Archiv/").Ok(HttpStatusCode.NoContent);
        Assert.Equal("folder", Assert.Single((await server.Get<TrashService>().ListAsync(server.System, new ListQuery())).Items).Kind);

        // Einen Ordner, den jemand „Alt.old“ nennt, hält niemand für eine Hilfsdatei.
        await drive.MoveAsync("/Alt", "/Alt.old").Ok(HttpStatusCode.Created);
        Assert.Contains("Alt.old", (await server.Folders().TreeAsync(server.System)).Items.Select(f => f.Name));
    }

    [Fact]
    public async Task Moving_one_file_over_another_replaces_its_content()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var target = await server.PutAsync("Paket.plakette", Samples.Template("Alt"));
        var source = await server.PutAsync("Entwurf.plakette", Samples.Template("Neu"));
        var (drive, _) = await ConnectAsync(server);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.MoveAsync("/Entwurf.plakette", "/Paket.plakette", overwrite: false)).Status);
        await drive.MoveAsync("/Entwurf.plakette", "/Paket.plakette").Ok(HttpStatusCode.NoContent);
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, target.Id)).Count);
        Assert.Contains("Neu", (await drive.SendAsync("GET", "/Paket.plakette")).Text, StringComparison.Ordinal);
        await server.Files().GetAsync(server.System, source.Id).Throws(CommonErrors.NotFound);
    }

    [DbTheory]
    public async Task Own_properties_are_kept_and_those_of_the_server_are_not_writable(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Liste.csv", Samples.Text("1"));
        var (drive, _) = await ConnectAsync(server);
        XName color = XName.Get("farbe", "http://example.com/ns");
        static string Update(string set) => $"""<?xml version="1.0"?><D:propertyupdate xmlns:D="DAV:" xmlns:E="http://example.com/ns">{set}</D:propertyupdate>""";
        await drive.SendAsync("PROPPATCH", "/Liste.csv", Update("<D:set><D:prop><E:farbe xml:lang=\"de\">rot &amp; <E:ton>hell</E:ton></E:farbe></D:prop></D:set>")).Ok(HttpStatusCode.MultiStatus);
        var file = Responses(await drive.SendAsync("PROPFIND", "/Liste.csv", null, ("Depth", "0")))[0];
        Assert.Equal("rot & hell", Property(file, color)!.Value);
        Assert.Equal("de", Property(file, color)!.Attribute(XNamespace.Xml + "lang")!.Value);
        await drive.MoveAsync("/Liste.csv", "/Neu.csv").Ok();
        Assert.NotNull(Property(Responses(await drive.SendAsync("PROPFIND", "/Neu.csv", null, ("Depth", "0")))[0], color));

        // Alles oder nichts
        var mixed = await drive.SendAsync("PROPPATCH", "/Neu.csv", Update("<D:remove><D:prop><E:farbe/></D:prop></D:remove><D:set><D:prop><D:getetag>x</D:getetag></D:prop></D:set>")).Ok(HttpStatusCode.MultiStatus);
        Assert.Contains("403 Forbidden", mixed.Text, StringComparison.Ordinal);
        Assert.Contains("424 Failed Dependency", mixed.Text, StringComparison.Ordinal);
        Assert.NotNull(Property(Responses(await drive.SendAsync("PROPFIND", "/Neu.csv", null, ("Depth", "0")))[0], color));
        await drive.SendAsync("PROPPATCH", "/Neu.csv", Update("<D:remove><D:prop><E:farbe/></D:prop></D:remove>")).Ok();
        Assert.Null(Property(Responses(await drive.SendAsync("PROPFIND", "/Neu.csv", null, ("Depth", "0")))[0], color));

        // Kein Einbinden fremder Dateien, kein Aufblähen
        Assert.Equal(HttpStatusCode.BadRequest, (await drive.SendAsync("PROPFIND", "/", """<?xml version="1.0"?><!DOCTYPE x [<!ENTITY a "b">]><propfind xmlns="DAV:"><allprop/></propfind>""", ("Depth", "0"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await drive.SendAsync("PROPFIND", "/", "kein XML", ("Depth", "0"))).Status);
        var deep = string.Concat(Enumerable.Repeat("<a>", 5000)) + string.Concat(Enumerable.Repeat("</a>", 5000));
        Assert.Equal(HttpStatusCode.BadRequest, (await drive.SendAsync("PROPFIND", "/", $"<propfind xmlns=\"DAV:\"><prop>{deep}</prop></propfind>", ("Depth", "0"))).Status);
    }

    [Fact]
    public async Task Conditions_protect_against_overwriting()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.PutAsync("Liste.csv", Samples.Text("1"));
        var (drive, _) = await ConnectAsync(server);
        var tag = (await drive.SendAsync("HEAD", "/Liste.csv")).Headers["ETag"];
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.PutAsync("/Liste.csv", Samples.Text("2"), ("If-None-Match", "*"))).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.PutAsync("/Fehlt.csv", Samples.Text("2"), ("If-Match", "*"))).Status);
        var saved = await drive.PutAsync("/Liste.csv", Samples.Text("2"), ("If-Match", tag)).Ok();
        Assert.NotEqual(tag, saved.Headers["ETag"]);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.PutAsync("/Liste.csv", Samples.Text("3"), ("If-Match", tag))).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.PutAsync("/Liste.csv", Samples.Text("3"), ("If", $"([{tag}])"))).Status);
        await drive.PutAsync("/Liste.csv", Samples.Text("3"), ("If", $"(<urn:uuid:falsch>) (Not <DAV:no-lock> [{saved.Headers["ETag"]}])")).Ok();
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await drive.PutAsync("/Liste.csv", Samples.Text("4"), ("If", "<http://anderswo.example/x> ([\"y\"])"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await drive.PutAsync("/Liste.csv", Samples.Text("4"), ("If", "(<offen"))).Status);
    }

    [Fact]
    public async Task Side_files_have_a_limit()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var (drive, _) = await ConnectAsync(server);
        await server.ChangeAsync<LibrarySettings>(s => s with { MaxFileMegabytes = 1 });
        for (var i = 0; i < 4; i++) await drive.PutAsync($"/{i}.tmp", new byte[1024 * 1024]).Ok(HttpStatusCode.Created);
        await drive.PutAsync("/5.tmp", new byte[1]).Fails(ClientErrors.DriveFull);
        await drive.PutAsync("/1.tmp", new byte[1]).Ok(HttpStatusCode.NoContent);
        await drive.PutAsync("/groß.csv", new byte[1024 * 1024 + 1]).Fails(LibraryErrors.FileTooLarge);
    }
}
