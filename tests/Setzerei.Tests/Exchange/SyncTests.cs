// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Audit;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Approval;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Exchange;

/// <summary>Abgleich der Ablage zwischen zwei Servern.</summary>
public sealed class SyncTests
{
    [DbTheory]
    public async Task The_target_fetches_what_the_source_released(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("Bilder/Logo.png", Samples.Png());
        var template = await pair.Source.PutAsync("Versand/Paket/Adresse.plakette", Samples.Template(), comment: "Erste Fassung");
        await pair.Source.Files().UpdateAsync(pair.Source.System, template.Id, new FileInput { Description = "Für Pakete", Tags = new[] { "DHL", "groß" } }, null);
        await pair.Source.FolderAsync("Leer");
        var source = await pair.AddSourceAsync();
        Assert.Equal(("Entwicklung", "Test", 0), (source.Name, source.Remote!.Name, source.Files));

        var preview = await pair.PreviewAsync(source);
        Assert.Equal((2, 0, 0), (preview.Total, preview.Waiting, preview.Done));
        Assert.Equal(["Bilder/Logo.png", "Versand/Paket/Adresse.plakette"], (await pair.EntriesAsync(preview)).Select(e => e.Path));
        Assert.Null(await pair.FindAsync("Versand/Paket/Adresse.plakette")); // eine Vorschau ändert nichts
        await pair.Runs.StartAsync(pair.Target.System, preview.Id);
        var run = await pair.WaitAsync(preview.Id, SyncRunState.Done);
        Assert.Equal((2, 0, 0), (run.Done, run.Failed, run.Waiting));

        var file = await pair.FileAsync("Versand/Paket/Adresse.plakette");
        Assert.Equal(("1.0", "1.0", "Für Pakete"), (file.Revision, file.PublishedRevision, file.Description));
        Assert.Equal(["DHL", "groß"], file.Tags.Order());
        Assert.Equal(Samples.Template(), await pair.ContentAsync("Versand/Paket/Adresse.plakette"));
        var origin = await pair.Runs.OriginAsync(pair.Target.System, file.Id);
        Assert.Equal((source.Id, true), (origin.Source!.Id, origin.Protected));
        Assert.Equal(("Test", "1.0", "sync"), (origin.Revisions[0].SourceName, origin.Revisions[0].Number, origin.Revisions[0].Kind));

        // Unverändert: nichts zu tun, kein Inhalt noch einmal geholt.
        pair.Line.Requests.Clear();
        var again = await pair.PreviewAsync(source);
        Assert.Equal((0, 2), (again.Total, again.Unchanged));
        Assert.DoesNotContain(pair.Line.Requests, p => p.Contains("/content/"));

        await pair.Source.PutAsync("Versand/Paket/Adresse.plakette", Samples.Template("Neu"), conflict: UploadConflict.Revision, comment: "Größere Schrift");
        await pair.SyncAsync(source);
        file = await pair.FileAsync("Versand/Paket/Adresse.plakette");
        Assert.Equal(("1.1", "1.1", 2), (file.Revision, file.PublishedRevision, file.RevisionCount));
        Assert.Equal("Größere Schrift", (await pair.Target.Files().RevisionsAsync(pair.Target.System, file.Id))[0].Comment);
        Assert.True((await pair.Target.Get<AuditService>().VerifyAsync(pair.Target.System)).Ok);
    }

    [DbTheory]
    public async Task Moves_properties_retired_and_deleted_files_follow(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var from = pair.Source;
        var one = await from.PutAsync("Alt/Eins.plakette", Samples.Template("1"));
        var two = await from.PutAsync("Alt/Zwei.plakette", Samples.Template("2"));
        var three = await from.PutAsync("Alt/Drei.txt", [65]);
        var source = await pair.AddSourceAsync(new SyncDefinition { TargetFolderId = await pair.Target.FolderAsync("Zentrale") });
        await pair.SyncAsync(source);
        var id = (await pair.FileAsync("Zentrale/Alt/Eins.plakette")).Id;

        var folder = (await from.Folders().TreeAsync(from.System)).Items.Single(f => f.Name == "Alt");
        await from.Folders().UpdateAsync(from.System, folder.Id, new FolderInput { Name = "Neu" }, null);
        await from.Files().UpdateAsync(from.System, one.Id, new FileInput { Name = "Erste.plakette", Description = "umbenannt" }, null);
        await from.Files().UpdateAsync(from.System, two.Id, new FileInput { Retired = true }, null);
        await from.Get<TrashService>().DeleteFileAsync(from.System, three.Id, null);
        var run = await pair.SyncAsync(source);
        Assert.Equal((3, 1), (run.Total, run.Gone));
        Assert.Equal(id, (await pair.FileAsync("Zentrale/Neu/Erste.plakette")).Id);
        Assert.Equal("umbenannt", (await pair.FileAsync("Zentrale/Neu/Erste.plakette")).Description);
        Assert.True((await pair.FileAsync("Zentrale/Neu/Zwei.plakette")).Retired);

        // Gelöschtes wird gemeldet, nicht gelöscht, und beim nächsten Mal nicht noch einmal als Arbeit gezählt.
        var gone = await pair.FileAsync("Zentrale/Neu/Drei.txt");
        Assert.NotNull((await pair.Runs.OriginAsync(pair.Target.System, gone.Id)).GoneAt);
        Assert.Equal(1, (await pair.Sources.GetAsync(pair.Target.System, source.Id)).Gone);
        Assert.Equal((0, 1), ((await pair.PreviewAsync(source)) is var next ? (next.Total, next.Gone) : default));

        await from.Files().UpdateAsync(from.System, two.Id, new FileInput { Retired = false }, null);
        await pair.SyncAsync(source);
        Assert.False((await pair.FileAsync("Zentrale/Neu/Zwei.plakette")).Retired);
    }

    [DbTheory]
    public async Task Fetched_files_are_write_protected_until_the_source_is_removed(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template());
        await pair.Target.PutAsync("Eigenes/Mein.plakette", Samples.Template("eigenes"));
        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source);
        await pair.Target.PutAsync("Versand/Dazu.txt", [65]); // der Server selbst darf
        var admin = await pair.Target.SignInAsync();
        var file = await pair.FileAsync("Versand/Adresse.plakette");
        var access = (await pair.Target.Get<IAccessFactory>().ForUserAsync(pair.Target.AdminId))!;

        await pair.Target.Files().CheckOutAsync(access, file.Id).Throws(ExchangeErrors.Protected);
        await pair.Target.Files().UpdateAsync(access, file.Id, new FileInput { Name = "x.plakette" }, null).Throws(ExchangeErrors.Protected);
        await pair.Target.Files().SaveAsync(access, file.Id, Samples.Template("anders"), "x", null).Throws(ExchangeErrors.Protected);
        await pair.Target.Get<TrashService>().DeleteFileAsync(access, file.Id, null).Throws(ExchangeErrors.Protected);
        await pair.Target.PutAsync("Versand/Neu.txt", [65], access).Throws(ExchangeErrors.Protected);
        await pair.Target.PutAsync("Versand/Unter/Neu.txt", [65], access).Throws(ExchangeErrors.Protected);
        var folder = (await pair.Target.Folders().TreeAsync(access)).Items.Single(f => f.Name == "Versand");
        Assert.Equal("Entwicklung", folder.ProtectedBy);
        Assert.DoesNotContain(FolderRight.Write, folder.Rights);
        await pair.Target.Folders().UpdateAsync(access, folder.Id, new FolderInput { Name = "Weg" }, null).Throws(ExchangeErrors.Protected);
        await pair.Target.Get<TrashService>().DeleteFolderAsync(access, folder.Id, null).Throws(ExchangeErrors.Protected);
        await pair.Target.Files().CheckOutAsync(access, (await pair.FileAsync("Eigenes/Mein.plakette")).Id); // Eigenes bleibt frei
        await admin.GetAsync($"/library/files/{file.Id}/origin").Ok();

        await pair.Sources.DeleteAsync(access, source.Id, null);
        await pair.Target.Files().UpdateAsync(access, file.Id, new FileInput { Name = "x.plakette" }, null);
        Assert.Single((await pair.Runs.OriginAsync(access, file.Id)).Revisions); // die Herkunft bleibt nachvollziehbar
    }

    [DbTheory]
    public async Task Conflicts_wait_for_a_decision(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        foreach (var name in new[] { "Behalten", "Nehmen", "Daneben" })
        {
            await pair.Source.PutAsync($"Test/{name}.plakette", Samples.Template("Quelle " + name));
            await pair.Target.PutAsync($"Test/{name}.plakette", Samples.Template("Ziel " + name));
        }
        await pair.Source.PutAsync("Test/Gleich.plakette", Samples.Template("gleich"));
        await pair.Target.PutAsync("Test/Gleich.plakette", Samples.Template("gleich"));
        var source = await pair.AddSourceAsync(new SyncDefinition { Protect = false });

        var run = await pair.PreviewAsync(source);
        Assert.Equal((4, 3), (run.Total, run.Waiting));
        var entries = (await pair.EntriesAsync(run)).ToDictionary(e => e.Name);
        Assert.Equal(SyncAction.Link, entries["Gleich.plakette"].Action);
        Assert.Equal(SyncConflict.NameTaken, entries["Behalten.plakette"].Conflict);
        await pair.Runs.DecideAsync(pair.Target.System, run.Id, [new SyncDecisionInput(entries["Gleich.plakette"].Id, SyncDecision.Rename)]).Throws(CommonErrors.Invalid);
        run = await pair.Runs.DecideAsync(pair.Target.System, run.Id, [
            new SyncDecisionInput(entries["Behalten.plakette"].Id, SyncDecision.Keep), new SyncDecisionInput(entries["Nehmen.plakette"].Id, SyncDecision.Take), new SyncDecisionInput(entries["Daneben.plakette"].Id, SyncDecision.Rename)]);
        Assert.Equal(0, run.Waiting);
        await pair.Runs.StartAsync(pair.Target.System, run.Id);
        await pair.WaitAsync(run.Id, SyncRunState.Done);
        Assert.Equal(Samples.Template("Ziel Behalten"), await pair.ContentAsync("Test/Behalten.plakette"));
        Assert.Equal(Samples.Template("Quelle Nehmen"), await pair.ContentAsync("Test/Nehmen.plakette"));
        Assert.Equal(2, (await pair.FileAsync("Test/Nehmen.plakette")).RevisionCount); // der hiesige Stand bleibt als ältere Fassung
        Assert.Equal(Samples.Template("Ziel Daneben"), await pair.ContentAsync("Test/Daneben.plakette"));
        Assert.Equal(5, (await pair.Target.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM library_files"))));

        // Nach „behalten“ fragt erst die nächste Fassung der Quelle wieder.
        Assert.Equal(0, (await pair.PreviewAsync(source)).Total);
        await pair.Source.PutAsync("Test/Behalten.plakette", Samples.Template("Quelle 2"), conflict: UploadConflict.Revision);
        // Hier geändert und dort geändert: ebenfalls eine Entscheidung.
        await pair.Target.PutAsync("Test/Nehmen.plakette", Samples.Template("Ziel 2"), conflict: UploadConflict.Revision);
        await pair.Source.PutAsync("Test/Nehmen.plakette", Samples.Template("Quelle 2"), conflict: UploadConflict.Revision);
        run = await pair.PreviewAsync(source);
        entries = (await pair.EntriesAsync(run)).ToDictionary(e => e.Name);
        Assert.Equal((SyncConflict.NameTaken, SyncConflict.LocalChanges), (entries["Behalten.plakette"].Conflict, entries["Nehmen.plakette"].Conflict));
        await pair.Runs.StartAsync(pair.Target.System, run.Id); // ohne Entscheidung bleibt alles, wie es ist
        Assert.Equal(2, (await pair.WaitAsync(run.Id, SyncRunState.Partial)).Waiting);
        Assert.Equal(Samples.Template("Ziel 2"), await pair.ContentAsync("Test/Nehmen.plakette"));
    }

    [DbTheory]
    public async Task Deleted_here_and_changed_since_the_preview(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("a.txt", [65]);
        await pair.Source.PutAsync("b.txt", [66]);
        var source = await pair.AddSourceAsync(new SyncDefinition { Protect = false });
        await pair.SyncAsync(source);
        await pair.Target.Get<TrashService>().DeleteFileAsync(pair.Target.System, (await pair.FileAsync("a.txt")).Id, null);
        var run = await pair.PreviewAsync(source);
        Assert.Equal(SyncConflict.DeletedHere, Assert.Single(await pair.EntriesAsync(run)).Conflict);
        await pair.SyncAsync(source, decide: SyncDecision.Take);
        Assert.Equal([65], await pair.ContentAsync("a.txt"));

        await pair.Source.PutAsync("b.txt", [67], conflict: UploadConflict.Revision);
        run = await pair.PreviewAsync(source);
        await pair.Target.PutAsync("b.txt", [68], conflict: UploadConflict.Revision);
        await pair.Runs.StartAsync(pair.Target.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Partial);
        Assert.Equal(ExchangeErrors.ChangedMeanwhile.Code, Assert.Single(await pair.EntriesAsync(run)).Error!.Code);
        Assert.Equal([68], await pair.ContentAsync("b.txt"));
    }

    [DbTheory]
    public async Task Only_released_revisions_travel_with_the_names_of_their_approvers(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Versand");
        var released = await bench.ReleasedAsync("Versand/Frei.plakette");
        await bench.Server.PutAsync("Versand/Frei.plakette", Samples.Template("Entwurf"), bench.Greta, UploadConflict.Revision);
        await bench.Server.PutAsync("Versand/Nur Entwurf.plakette", Samples.Template("Entwurf"), bench.Greta);
        var pair = await ServerPair.StartAsync(kind, bench.Server);
        await using var target = pair.Target; // die Quelle gehört dem Prüfstand
        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source);
        Assert.Equal(Samples.Template("Freigegeben"), await pair.ContentAsync("Versand/Frei.plakette"));
        Assert.Null(await pair.FindAsync("Versand/Nur Entwurf.plakette"));
        var origin = Assert.Single((await pair.Runs.OriginAsync(pair.Target.System, (await pair.FileAsync("Versand/Frei.plakette")).Id)).Revisions);
        Assert.Equal((released.PublishedRevision, "Greta", "Frank"), (origin.Number, origin.Author, origin.Publisher));
        Assert.Contains(origin.Approvals, a => a.By == "Frank" && a.Status == Core.Approval.ApprovalStatus.Published);
    }

    [DbTheory]
    public async Task A_key_shows_only_its_folders_and_can_be_revoked(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("Offen/Unter/a.txt", [65]);
        await pair.Source.PutAsync("Geheim/b.txt", [66]);
        var secret = (await pair.Source.PutAsync("c.txt", [67])).Id;
        var partners = pair.Source.Get<PartnerService>();
        var folder = await pair.Source.FolderAsync("Offen/Unter");
        await partners.UpdateAsync(pair.Source.System, pair.Partner.Id, new PartnerInput { FolderIds = new[] { folder } }, null);
        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source);
        Assert.Equal(1, await pair.Target.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM library_files")));
        await pair.FileAsync("Offen/Unter/a.txt");

        // Ein Inhalt außerhalb ist auch mit bekannter Prüfsumme nicht zu holen.
        var hash = await pair.Source.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT content_sha256 FROM library_revisions WHERE file_id = @secret", new { secret }));
        using var client = new HttpClient(pair.Line.Open((_, _, _, _) => true));
        client.DefaultRequestHeaders.Authorization = new("Bearer", pair.Key);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{ServerPair.Url}/api/v1/sync/feed/content/{hash}")).StatusCode);

        var detail = await partners.GetAsync(pair.Source.System, pair.Partner.Id);
        Assert.Equal("Test", detail.LastUsedName);
        await partners.DeleteAsync(pair.Source.System, pair.Partner.Id, null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{ServerPair.Url}/api/v1/sync/feed/manifest")).StatusCode);
        Assert.Equal(ExchangeErrors.KeyRejected.Code, (await pair.PreviewAsync(source, SyncRunState.Failed)).Error!.Code);
        Assert.Equal(ExchangeErrors.KeyRejected.Code, (await pair.Sources.GetAsync(pair.Target.System, source.Id)).LastError!.Code);
    }

    [DbTheory]
    public async Task An_interrupted_run_continues_where_it_stopped(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        for (var i = 0; i < 12; i++) await pair.Source.PutAsync($"Test/{i:00}.txt", [(byte)(65 + i)]);
        var source = await pair.AddSourceAsync();
        var fetched = 0;
        pair.Line.Disturb = r => r.RequestUri!.AbsolutePath.Contains("/content/") && Interlocked.Increment(ref fetched) > 5 ? throw new HttpRequestException("Leitung weg") : null;
        var run = await pair.SyncAsync(source, SyncRunState.Failed);
        Assert.Equal((5, ExchangeErrors.Unreachable.Code), (run.Done, run.Error!.Code));

        // Auch ein Neustart mittendrin ändert daran nichts.
        pair.Line.Disturb = null;
        pair.Line.Requests.Clear();
        await pair.Target.StopAsync();
        await pair.RestartTargetAsync();
        await pair.Runs.ResumeAsync(pair.Target.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Done);
        Assert.Equal((12, 0), (run.Done, run.Failed));
        Assert.Equal(7, pair.Line.Requests.Count(p => p.Contains("/content/")));
        Assert.Single(pair.Line.Requests, p => p.EndsWith("/manifest", StringComparison.Ordinal)); // gilt noch, was geplant war?
        await pair.Runs.ResumeAsync(pair.Target.System, run.Id).Throws(ExchangeErrors.RunState);
    }

    [DbTheory]
    public async Task Damaged_content_is_never_stored(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("a.txt", [65]);
        await pair.Source.PutAsync("b.txt", [66]);
        var source = await pair.AddSourceAsync();
        pair.Line.Change = (path, bytes) => path.Contains("/content/") && bytes is [65] ? [90] : bytes;
        var run = await pair.SyncAsync(source, SyncRunState.Partial);
        Assert.Equal((1, 1), (run.Done, run.Failed));
        Assert.Null(await pair.FindAsync("a.txt"));
        pair.Line.Change = null;
        await pair.Runs.ResumeAsync(pair.Target.System, run.Id);
        await pair.WaitAsync(run.Id, SyncRunState.Done);
        Assert.Equal([65], await pair.ContentAsync("a.txt"));
    }

    [DbTheory]
    public async Task Schedules_run_alone_and_leave_conflicts(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("a.txt", [65]);
        await pair.Target.PutAsync("b.txt", [1]);
        await pair.Source.PutAsync("b.txt", [66]);
        var source = await pair.AddSourceAsync(new SyncDefinition { Schedule = new SyncSchedule { Kind = ScheduleKind.Interval, Minutes = 60 } });
        Assert.NotNull(source.NextRunAt);
        pair.Target.Time.Advance(TimeSpan.FromMinutes(61));
        SyncRunItem? run = null;
        for (var i = 0; i < 1000 && run is null; i++)
        {
            await Task.Delay(20);
            run = (await pair.Runs.ListAsync(pair.Target.System, new ListQuery { Limit = 5 })).Items.FirstOrDefault(r => r.State == SyncRunState.Partial);
        }
        Assert.Equal((SyncOccasion.Schedule, 1, 1), (run!.Occasion, run.Done, run.Waiting));
        Assert.Equal([1], await pair.ContentAsync("b.txt"));
        Assert.True((await pair.Sources.GetAsync(pair.Target.System, source.Id)).NextRunAt > pair.Target.Time.GetUtcNow());
    }

    [DbTheory]
    public async Task A_copy_of_this_server_is_refused_as_a_source(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var id = await pair.Source.Get<SourceService>().InstanceAsync(pair.Source.System);
        await pair.Sources.InstanceAsync(pair.Target.System);
        await pair.Target.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_instance SET id = @id", new { id }));
        await pair.RestartTargetAsync();
        await pair.AddSourceAsync().Throws(ExchangeErrors.SameServer);
        await pair.Sources.RenewInstanceAsync(pair.Target.System);
        await pair.AddSourceAsync();
        await pair.Sources.CreateAsync(pair.Target.System, new SourceInput { Name = "x", Url = "http://fern.example", Key = pair.Key }).Throws(CommonErrors.Invalid);
        await pair.Sources.CreateAsync(pair.Target.System, new SourceInput { Name = "x", Url = ServerPair.Url, Key = "falsch" }).Throws(CommonErrors.Invalid);
    }

    [DbTheory]
    public async Task Files_travel_on_but_never_back_to_their_origin(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template());
        await pair.SyncAsync(await pair.AddSourceAsync());
        await pair.Target.PutAsync("Eigenes.txt", [65]);
        var next = await ServerPair.StartAsync(kind, pair.Target);
        await using var third = next.Target;
        var source = await next.AddSourceAsync(name: "Zweiter");
        await next.SyncAsync(source);
        var origin = await next.Runs.OriginAsync(third.System, (await next.FileAsync("Versand/Adresse.plakette")).Id);
        Assert.Equal("Zweiter", origin.Source!.Name);

        // Derselbe Umweg für den Ursprung selbst: Was von ihm kam, wird ihm nicht wieder angeboten.
        await next.Sources.DeleteAsync(third.System, source.Id, null);
        var first = await pair.Source.Get<SourceService>().InstanceAsync(pair.Source.System);
        await third.Files().UpdateAsync(third.System, (await next.FileAsync("Versand/Adresse.plakette")).Id, new FileInput { Name = "Anders.plakette" }, null);
        await third.Files().UpdateAsync(third.System, (await next.FileAsync("Eigenes.txt")).Id, new FileInput { Name = "Anders.txt" }, null);
        await third.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_instance SET id = @first", new { first }));
        await next.RestartTargetAsync();
        var entries = await next.EntriesAsync(await next.PreviewAsync(await next.AddSourceAsync(name: "Zweiter")));
        Assert.Equal(["Eigenes.txt"], entries.Select(e => e.Name));
    }

    [DbTheory]
    public async Task A_run_can_be_stopped_and_continued(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        for (var i = 0; i < 10; i++) await pair.Source.PutAsync($"Test/{i:00}.txt", [(byte)(65 + i)]);
        var run = await pair.PreviewAsync(await pair.AddSourceAsync());
        var fetched = 0;
        pair.Line.Disturb = r =>
        {
            // Mitten in der Übertragung: Die vierte Datei wartet, bis der Wunsch gespeichert ist.
            if (r.RequestUri!.AbsolutePath.Contains("/content/") && Interlocked.Increment(ref fetched) == 4)
                Task.Run(() => pair.Runs.CancelAsync(pair.Target.System, run.Id)).Wait(TimeSpan.FromSeconds(20));
            return null;
        };
        await pair.Runs.StartAsync(pair.Target.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Canceled);
        Assert.InRange(run.Done, 3, 9);
        await pair.Runs.ResumeAsync(pair.Target.System, run.Id);
        Assert.Equal(10, (await pair.WaitAsync(run.Id, SyncRunState.Done)).Done);
    }

    [DbTheory]
    public async Task File_details_name_the_source(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template());
        await pair.Target.PutAsync("Eigenes.txt", [65]);
        await pair.SyncAsync(await pair.AddSourceAsync());
        var admin = await pair.Target.SignInAsync();
        var fetched = await admin.GetAsync("/library/files/" + (await pair.FileAsync("Versand/Adresse.plakette")).Id).Ok();
        Assert.Equal(("Entwicklung", true), ((string?)fetched["protectedBy"], (bool)fetched["foreign"]!));
        var own = await admin.GetAsync("/library/files/" + (await pair.FileAsync("Eigenes.txt")).Id).Ok();
        Assert.Equal((null, false), ((string?)own["protectedBy"], (bool)own["foreign"]!));
    }
}
