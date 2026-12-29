// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Clients;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Clients;
using Setzerei.Tests.Exchange;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Integration;

/// <summary>Netzlaufwerk und Abgleich auf demselben Server: Geholtes bleibt geschützt, und keiner verliert, was der andere noch braucht.</summary>
public sealed class DriveSyncTests
{
    private const HttpStatusCode Locked = HttpStatusCode.Locked;
    private const string LockBody = """<lockinfo xmlns="DAV:"><lockscope><exclusive/></lockscope><locktype><write/></locktype></lockinfo>""";
    private const string PropertyBody = """<propertyupdate xmlns="DAV:"><set><prop><farbe xmlns="urn:test">rot</farbe></prop></set></propertyupdate>""";

    [DbTheory]
    public async Task Fetched_files_are_read_only_on_the_drive_until_the_source_is_gone(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template("Quelle"));
        await pair.Target.PutAsync("Eigenes/Mein.plakette", Samples.Template("eigenes"));
        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source);
        var (drive, access) = await Drive.ConnectAsync(pair.Target, Samples.Manager);
        const string file = "/Versand/Adresse.plakette";
        Assert.Contains("Quelle", (await drive.SendAsync("GET", file).Ok()).Text, StringComparison.Ordinal);

        // Schon das Sperren scheitert: Programme öffnen dann schreibgeschützt.
        Assert.Equal(Locked, (await drive.SendAsync("LOCK", file, LockBody)).Status);
        Assert.Equal(Locked, (await drive.PutAsync(file, Samples.Template("anders"))).Status);
        Assert.Equal(Locked, (await drive.SendAsync("DELETE", file)).Status);
        Assert.Equal(Locked, (await drive.MoveAsync(file, "/Eigenes/Adresse.plakette")).Status);
        Assert.Equal(Locked, (await drive.MoveAsync("/Eigenes/Mein.plakette", "/Versand/Mein.plakette")).Status);
        Assert.Equal(Locked, (await drive.MoveAsync("/Eigenes/Mein.plakette", file)).Status);
        Assert.Equal(Locked, (await drive.PutAsync("/Versand/Neu.plakette", Samples.Template("neu"))).Status);
        Assert.Equal(Locked, (await drive.SendAsync("MKCOL", "/Versand/Unterordner")).Status);
        Assert.Equal(Locked, (await drive.SendAsync("PROPPATCH", "/Versand", PropertyBody)).Status);
        Assert.Equal(Locked, (await drive.SendAsync("DELETE", "/Versand")).Status);
        Assert.Equal(Locked, (await drive.MoveAsync("/Versand", "/Anders")).Status);

        // Speichern über eine Hilfsdatei: Sie selbst darf daneben liegen, die Vorlage ersetzen darf sie nicht.
        await drive.PutAsync("/Versand/~Adresse.tmp", Samples.Template("anders")).Ok(HttpStatusCode.Created);
        Assert.Equal(Locked, (await drive.MoveAsync("/Versand/~Adresse.tmp", file)).Status);
        await drive.SendAsync("DELETE", "/Versand/~Adresse.tmp").Ok();
        Assert.Equal(Samples.Template("Quelle"), await pair.ContentAsync("Versand/Adresse.plakette"));
        Assert.Equal(1, (await pair.FileAsync("Versand/Adresse.plakette")).RevisionCount);
        Assert.Null(await pair.FindAsync("Versand/Neu.plakette"));

        // Der Grund steht auf der Seite der Person.
        var state = await pair.Target.Get<ClientService>().StatusAsync(access);
        Assert.Contains(state.Refusals, r => r.Path == "Versand/Adresse.plakette" && r.Error.Code == ExchangeErrors.Protected.Code);

        // Kopieren in den eigenen Bereich ist erlaubt, und dort ist alles frei.
        await drive.SendAsync("COPY", file, null, ("Destination", "http://localhost/dav/Eigenes/Kopie.plakette")).Ok(HttpStatusCode.Created);
        await drive.PutAsync("/Eigenes/Kopie.plakette", Samples.Template("eigene Kopie")).Ok();

        await pair.Sources.DeleteAsync(pair.Target.System, source.Id, null);
        await drive.PutAsync(file, Samples.Template("jetzt frei")).Ok();
        Assert.Equal(Samples.Template("jetzt frei"), await pair.ContentAsync("Versand/Adresse.plakette"));
    }

    [DbTheory]
    public async Task Work_begun_before_the_protection_is_neither_lost_nor_slipped_in(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var remote = await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template("Eins"));
        var source = await pair.AddSourceAsync(new SyncDefinition { Protect = false });
        await pair.SyncAsync(source);
        var (drive, access) = await Drive.ConnectAsync(pair.Target);
        const string path = "/Versand/Adresse.plakette";
        var token = await drive.LockAsync(path);
        await drive.PutAsync(path, Samples.Template("in Arbeit"), ("If", $"(<{token}>)")).Ok();
        var id = (await pair.FileAsync("Versand/Adresse.plakette")).Id;

        // Der Abgleich überschreibt nichts Ausgechecktes, auch nicht mit der Entscheidung „übernehmen“.
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template("Zwei"), conflict: UploadConflict.Revision);
        var run = await pair.PreviewAsync(source);
        await pair.Runs.StartAsync(pair.Target.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Partial);
        Assert.Equal((0, 1), (run.Done, run.Failed));
        Assert.Equal(LibraryErrors.CheckedOut.Key, Assert.Single(await pair.EntriesAsync(run)).Error!.Key);
        Assert.Contains("in Arbeit", (await drive.SendAsync("GET", path).Ok()).Text, StringComparison.Ordinal);

        // Jemand schaltet den Schreibschutz ein: Einchecken geht nicht mehr, der Zwischenstand bleibt, der Grund steht dabei.
        source = await pair.Sources.GetAsync(pair.Target.System, source.Id);
        await pair.Sources.UpdateAsync(pair.Target.System, source.Id, new SourceInput { Definition = new SyncDefinition { Protect = true } }, source.Version);
        await drive.UnlockAsync(path, token).Ok(HttpStatusCode.NoContent);
        Assert.NotNull((await pair.Target.Files().GetAsync(access, id)).CheckedOut);
        Assert.Equal(Samples.Template("Eins"), await pair.ContentAsync("Versand/Adresse.plakette"));
        var refusal = Assert.Single((await pair.Target.Get<ClientService>().StatusAsync(access)).Refusals);
        Assert.Equal(("checkIn", ExchangeErrors.Protected.Code), (refusal.Action, refusal.Error.Code));
        Assert.Equal(Samples.Template("in Arbeit"), (await pair.Target.Files().ContentAsync(access, id, "working")).Bytes);

        // Verwerfen geht immer; danach holt der Abgleich die neue Fassung.
        await pair.Target.Files().DiscardAsync(access, id);
        await pair.SyncAsync(source);
        Assert.Equal(Samples.Template("Zwei"), await pair.ContentAsync("Versand/Adresse.plakette"));
        Assert.Equal(remote.Name, (await pair.FileAsync("Versand/Adresse.plakette")).Name);
    }

    [DbTheory]
    public async Task What_another_server_fetched_keeps_its_content_under_its_number(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var (drive, _) = await Drive.ConnectAsync(pair.Source);
        const string path = "/Paket.plakette";
        await drive.PutAsync(path, Samples.Template("Eins")).Ok(HttpStatusCode.Created);
        await drive.PutAsync(path, Samples.Template("Zwei")).Ok();
        var file = await pair.Source.Files().FindAsync(pair.Source.System, "Paket.plakette");
        Assert.Single(await pair.Source.Files().RevisionsAsync(pair.Source.System, file.Id)); // kurz nacheinander: eine Fassung

        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source);
        pair.Source.Time.Advance(TimeSpan.FromSeconds(5));
        await drive.PutAsync(path, Samples.Template("Drei")).Ok();
        Assert.Equal(2, (await pair.Source.Files().RevisionsAsync(pair.Source.System, file.Id)).Count); // die geholte bleibt, wie sie war
        await pair.SyncAsync(source);
        var here = await pair.FileAsync("Paket.plakette");
        Assert.Equal(Samples.Template("Drei"), await pair.ContentAsync("Paket.plakette"));
        var there = (await pair.Source.Files().RevisionsAsync(pair.Source.System, file.Id)).ToDictionary(r => r.Number, r => r.ContentSha256);
        Assert.All(await pair.Target.Files().RevisionsAsync(pair.Target.System, here.Id), r => Assert.Equal(there[r.Number], r.ContentSha256));
        Assert.Equal(0, (await pair.PreviewAsync(source)).Total);
    }

    [DbTheory]
    public async Task Cleaning_up_drafts_keeps_what_syncs_and_open_work_need(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("Adresse.plakette", Samples.Template("Quelle"));
        var source = await pair.AddSourceAsync(new SyncDefinition { Protect = false });
        await pair.SyncAsync(source);
        var target = pair.Target;
        var file = await pair.FileAsync("Adresse.plakette");
        var fetched = Assert.Single(await target.Files().RevisionsAsync(target.System, file.Id)).Id;
        for (var i = 1; i <= 4; i++) await target.PutAsync("Adresse.plakette", Samples.Template($"hier {i}"), conflict: UploadConflict.Revision);
        await target.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE library_revisions SET published_at = NULL WHERE file_id = @Id", new { file.Id }));
        var (drive, access) = await Drive.ConnectAsync(target);
        target.Time.Advance(TimeSpan.FromDays(30));
        var token = await drive.LockAsync("/Adresse.plakette");
        await drive.PutAsync("/Adresse.plakette", Samples.Template("in Arbeit"), ("If", $"(<{token}>)")).Ok();

        var result = await target.Get<DraftCleanup>().RunAsync(target.System, new DraftRule { Keep = 1, Days = 1 });
        Assert.Equal((3, 1), (result.Revisions, result.InUse)); // die geholte Fassung zeigt dem Abgleich, dass hier geändert wurde
        Assert.Contains(fetched, (await target.Files().RevisionsAsync(target.System, file.Id)).Select(r => r.Id));
        await drive.UnlockAsync("/Adresse.plakette", token).Ok(HttpStatusCode.NoContent);
        Assert.Equal(Samples.Template("in Arbeit"), (await target.Files().ContentAsync(access, file.Id, null)).Bytes);

        await pair.Source.PutAsync("Adresse.plakette", Samples.Template("Quelle neu"), conflict: UploadConflict.Revision);
        Assert.Equal(SyncConflict.LocalChanges, Assert.Single(await pair.EntriesAsync(await pair.PreviewAsync(source))).Conflict);
    }

    [Fact]
    public async Task A_person_learns_of_fetched_changes_and_keeps_the_watch()
    {
        await using var pair = await ServerPair.StartAsync();
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template("Eins"));
        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source);
        var file = await pair.FileAsync("Versand/Adresse.plakette");
        var admin = await pair.Target.SignInAsync();
        await admin.PutAsync($"/me/watches/file/{file.Id}", new { mail = false }).Ok();
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template("Zwei"), conflict: UploadConflict.Revision);
        await pair.SyncAsync(source);
        Assert.Equal(1, (int)(await admin.GetAsync("/me/watches/news").Ok())["unseen"]!);
    }
}
