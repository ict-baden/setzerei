// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Variables;
using Setzerei.Core.WebApps;
using Setzerei.Tests.Approval;
using Setzerei.Tests.Library;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Exchange;

/// <summary>Was die Quelle jetzt anbietet, zählt: Zurückgenommenes, Älteres und Überholtes kommt nicht unbemerkt an.</summary>
public sealed class SyncOfferTests
{
    [DbTheory]
    public async Task A_run_stopped_while_comparing_ends(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("a.txt", [65]);
        var source = await pair.AddSourceAsync();
        pair.Line.Disturb = r =>
        {
            // Während die Quelle ihr Verzeichnis zusammenstellt, ist der Wunsch schon gespeichert.
            if (r.RequestUri!.AbsolutePath.EndsWith("/manifest", StringComparison.Ordinal))
                Task.Run(async () => await pair.Runs.CancelAsync(pair.Target.System, (await pair.Runs.ListAsync(pair.Target.System, new ListQuery())).Items[0].Id)).Wait(TimeSpan.FromSeconds(20));
            return null;
        };
        var run = await pair.PreviewAsync(source, SyncRunState.Canceled);
        Assert.Equal((0, false), (run.Total, run.Canceling));

        pair.Line.Disturb = null;
        await pair.Runs.ResumeAsync(pair.Target.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Ready);
        Assert.False(run.Canceling);
        // Auch ein Wunsch, der aus einer älteren Fassung stehen blieb, hält die Übernahme nicht an.
        await pair.Target.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_runs SET cancel = 1 WHERE id = @Id", new { run.Id }));
        Assert.False((await pair.Runs.GetAsync(pair.Target.System, run.Id)).Canceling);
        await pair.Runs.StartAsync(pair.Target.System, run.Id);
        Assert.Equal(1, (await pair.WaitAsync(run.Id, SyncRunState.Done)).Done);
    }

    [DbTheory]
    public async Task An_old_preview_brings_only_what_is_still_offered(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Versand", BuiltInWorkflows.Withdrawal);
        var known = await bench.ReleasedAsync("Versand/a.plakette", "bekannt");
        var other = await bench.ReleasedAsync("Versand/b.plakette", "unbekannt");
        var changed = await bench.ReleasedAsync("Versand/c.plakette", "erste");
        await bench.ReleasedAsync("Versand/d.plakette", "bleibt");
        var pair = await ServerPair.StartAsync(kind, bench.Server);
        await using var target = pair.Target;
        await target.PutAsync("Eigenes/gleich.plakette", Samples.Template("bekannt")); // der Inhalt liegt hier schon
        var run = await pair.PreviewAsync(await pair.AddSourceAsync());
        Assert.Equal(4, run.Total);

        await bench.MoveAsync(bench.Frank, known.Id, "withdrawn", released: true);
        await bench.MoveAsync(bench.Frank, other.Id, "withdrawn", released: true);
        await bench.Server.PutAsync("Versand/c.plakette", Samples.Template("zweite"), bench.Greta, UploadConflict.Revision);
        await bench.MoveAsync(bench.Greta, changed.Id, "approval");
        await bench.MoveAsync(bench.Frank, changed.Id, "released");
        target.Time.Advance(TimeSpan.FromDays(30));
        await pair.Runs.StartAsync(target.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Partial);
        Assert.Equal((1, 3), (run.Done, run.Failed));
        var errors = (await pair.EntriesAsync(run)).ToDictionary(e => e.Name, e => e.Error?.Code);
        Assert.Equal((ExchangeErrors.Withdrawn.Code, ExchangeErrors.Withdrawn.Code, ExchangeErrors.Superseded.Code, null), (errors["a.plakette"], errors["b.plakette"], errors["c.plakette"], errors["d.plakette"]));
        Assert.Null(await pair.FindAsync("Versand/a.plakette"));

        // Fortsetzen ändert daran nichts, solange die Quelle es nicht wieder anbietet.
        await pair.Runs.ResumeAsync(target.System, run.Id);
        Assert.Equal(3, (await pair.WaitAsync(run.Id, SyncRunState.Partial)).Failed);
        Assert.Null(await pair.FindAsync("Versand/a.plakette"));
        await pair.SyncAsync(await pair.Sources.GetAsync(target.System, run.Source.Id));
        Assert.Equal(Samples.Template("zweite"), await pair.ContentAsync("Versand/c.plakette"));
    }

    [DbTheory]
    public async Task A_long_run_asks_again_what_is_offered(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind, services: s => s.AddSingleton(new ExchangeTimes { Poll = TimeSpan.FromMilliseconds(100), Offer = TimeSpan.Zero, Retries = [] }));
        for (var i = 0; i < 4; i++) await pair.Source.PutAsync($"{i}.txt", [(byte)(65 + i)]);
        var last = await pair.Source.PutAsync("z.txt", [90]);
        var run = await pair.PreviewAsync(await pair.AddSourceAsync());
        pair.Line.Disturb = r =>
        {
            if (!r.RequestUri!.AbsolutePath.Contains("/content/")) return null;
            Task.Run(() => pair.Source.Get<TrashService>().DeleteFileAsync(pair.Source.System, last.Id, null).ContinueWith(_ => { }, TaskScheduler.Default)).Wait(TimeSpan.FromSeconds(20));
            return null;
        };
        await pair.Runs.StartAsync(pair.Target.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Partial);
        Assert.Equal((4, 1), (run.Done, run.Failed));
        Assert.Equal(ExchangeErrors.Withdrawn.Code, (await pair.EntriesAsync(run)).Single(e => e.Name == "z.txt").Error!.Code);
    }

    [DbTheory]
    public async Task An_older_version_waits_even_on_a_schedule(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var file = await pair.Source.PutAsync("Versand/a.txt", [65]);
        var first = await pair.Source.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT published_id FROM library_files WHERE id = @Id", new { file.Id }));
        await pair.Source.PutAsync("Versand/a.txt", [66], conflict: UploadConflict.Revision);
        var source = await pair.AddSourceAsync(new SyncDefinition { OnConflict = ConflictPolicy.Take, Schedule = new SyncSchedule { Kind = ScheduleKind.Interval, Minutes = 60 } });
        await pair.SyncAsync(source);

        // An der Quelle wurde eine Sicherung eingespielt.
        var second = await pair.Source.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT published_id FROM library_files WHERE id = @Id", new { file.Id }));
        await RestoreAsync(first!);
        var run = await ScheduledAsync(pair);
        Assert.Equal((0, 1), (run.Done, run.Waiting));
        var entry = Assert.Single(await pair.EntriesAsync(run));
        Assert.Equal((SyncConflict.Older, "1.0", SyncItemState.Waiting), (entry.Conflict, entry.RemoteNumber, entry.State));
        Assert.Equal([SyncDecision.Take, SyncDecision.Keep], entry.Choices);
        Assert.Equal([66], await pair.ContentAsync("Versand/a.txt"));

        await pair.SyncAsync(source, decide: SyncDecision.Keep);
        Assert.Equal(0, (await pair.PreviewAsync(source)).Total); // einmal entschieden, nicht wieder gefragt
        await RestoreAsync(second!);
        Assert.Equal(0, (await pair.PreviewAsync(source)).Total);
        await RestoreAsync(first!);
        await pair.Target.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_items SET ignored = NULL"));
        await pair.SyncAsync(source, decide: SyncDecision.Take);
        Assert.Equal([65], await pair.ContentAsync("Versand/a.txt"));

        Task RestoreAsync(string id) => pair.Source.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE library_files SET published_id = @id, latest_id = @id WHERE id = @file", new { id, file = file.Id }));
    }

    [DbTheory]
    public async Task The_same_number_with_an_earlier_release_is_older(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("a.txt", [65]);
        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source);
        // Gleiche Nummer, anderer Inhalt: nach einer Sicherung noch einmal vergeben.
        pair.Line.Change = Manifest(m => Revise(m, -1));
        Assert.Equal(SyncConflict.Older, Assert.Single(await pair.EntriesAsync(await pair.PreviewAsync(source))).Conflict);
        pair.Line.Change = Manifest(m => Revise(m, 1));
        Assert.Null(Assert.Single(await pair.EntriesAsync(await pair.PreviewAsync(source))).Conflict);

        static void Revise(JsonObject manifest, int days)
        {
            var revision = manifest["files"]![0]!["revision"]!;
            (revision["sha256"], revision["id"], revision["publishedAt"]) = (new string('a', 64), Ids.New(), DateTimeOffset.Parse((string)revision["publishedAt"]!, null).AddDays(days).ToString("O"));
        }
    }

    [DbTheory]
    public async Task A_withdrawn_approval_is_reported_and_can_block_printing_here(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Versand", BuiltInWorkflows.Withdrawal);
        var one = await bench.ReleasedAsync("Versand/eins.plakette", "eins");
        var two = await bench.ReleasedAsync("Versand/zwei.plakette", "zwei");
        var three = await bench.ReleasedAsync("Versand/drei.plakette", "drei");
        var pair = await ServerPair.StartAsync(kind, bench.Server);
        await using var target = pair.Target;
        // Auch wer Stilllegungen sonst nicht mitnimmt, erfährt davon; und ein Zeitplan entscheidet das nie allein.
        var source = await pair.AddSourceAsync(new SyncDefinition { Retire = false, OnConflict = ConflictPolicy.Take, Schedule = new SyncSchedule { Kind = ScheduleKind.Interval, Minutes = 60 } });
        await pair.SyncAsync(source);

        await bench.MoveAsync(bench.Frank, one.Id, "withdrawn", "Falscher Gefahrenhinweis", released: true);
        await bench.MoveAsync(bench.Frank, two.Id, "withdrawn", "Wird ersetzt", released: true);
        await bench.Server.Get<TrashService>().DeleteFileAsync(bench.System, three.Id, null);
        var run = await ScheduledAsync(pair);
        Assert.Equal((0, 2, 1), (run.Done, run.Waiting, run.Gone));
        var entries = (await pair.EntriesAsync(run)).ToDictionary(e => e.Name);
        var entry = entries["eins.plakette"];
        Assert.Equal((SyncAction.Withdrawn, SyncConflict.Withdrawn, "Falscher Gefahrenhinweis", "Frank"), (entry.Action, entry.Conflict, entry.Comment, entry.WithdrawnBy));
        Assert.NotNull(entry.WithdrawnAt);
        Assert.Equal([SyncDecision.Retire, SyncDecision.Keep], entry.Choices);
        Assert.Equal(SyncAction.Gone, entries["drei.plakette"].Action);
        Assert.False((await pair.FileAsync("Versand/eins.plakette")).Retired);
        Assert.Equal((2, 1), ((await pair.Sources.GetAsync(target.System, source.Id)) is var now ? (now.Withdrawn, now.Gone) : default));
        Assert.NotNull((await pair.Runs.OriginAsync(target.System, (await pair.FileAsync("Versand/eins.plakette")).Id)).WithdrawnAt);
        Assert.Equal(1, await WarningsAsync());

        run = await pair.PreviewAsync(source);
        entries = (await pair.EntriesAsync(run)).ToDictionary(e => e.Name);
        await pair.Runs.DecideAsync(target.System, run.Id, [new SyncDecisionInput(entries["eins.plakette"].Id, SyncDecision.Take)]).Throws(CommonErrors.Invalid);
        await pair.Runs.DecideAsync(target.System, run.Id, [new SyncDecisionInput(entries["eins.plakette"].Id, SyncDecision.Retire), new SyncDecisionInput(entries["zwei.plakette"].Id, SyncDecision.Keep)]);
        await pair.Runs.StartAsync(target.System, run.Id);
        await pair.WaitAsync(run.Id, SyncRunState.Done);
        Assert.Equal((true, false), ((await pair.FileAsync("Versand/eins.plakette")).Retired, (await pair.FileAsync("Versand/zwei.plakette")).Retired));
        Assert.Equal((0, 2), ((await pair.PreviewAsync(source)) is var next ? (next.Total, next.Unchanged) : default));
        Assert.Equal(1, await WarningsAsync()); // einmal gemeldet

        // Wieder freigegeben: Die Datei geht wieder in Betrieb, und eine neue Rücknahme fragt wieder.
        foreach (var file in new[] { one, two })
        {
            await bench.MoveAsync(bench.Greta, file.Id, "draft");
            await bench.MoveAsync(bench.Greta, file.Id, "approval");
            await bench.MoveAsync(bench.Frank, file.Id, "released");
        }
        await pair.PreviewAsync(source); // eine verworfene Vorschau ändert daran nichts
        await pair.SyncAsync(source);
        Assert.False((await pair.FileAsync("Versand/eins.plakette")).Retired);
        Assert.Equal(0, (await pair.Sources.GetAsync(target.System, source.Id)).Withdrawn);
        Assert.Null((await pair.Runs.OriginAsync(target.System, (await pair.FileAsync("Versand/zwei.plakette")).Id)).WithdrawnAt);
        await bench.MoveAsync(bench.Frank, two.Id, "withdrawn", "Doch nicht", released: true);
        Assert.Equal("Doch nicht", (await pair.EntriesAsync(await pair.PreviewAsync(source))).Single(e => e.Action == SyncAction.Withdrawn).Comment);

        Task<int> WarningsAsync() => target.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM history_events WHERE type = 'sync.withdrawn'"));
    }

    [DbTheory]
    public async Task A_version_never_returns_over_two_other_servers(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var first = pair.Source;
        await first.PutAsync("Versand/a.txt", [65]);
        await pair.SyncAsync(await pair.AddSourceAsync());
        var on = await ServerPair.StartAsync(kind, pair.Target);
        await using var third = on.Target;
        await on.SyncAsync(await on.AddSourceAsync());
        // Beim Ersten ist inzwischen eine neuere Fassung; vom Dritten käme die alte zurück und löste sie ab.
        await first.PutAsync("Versand/a.txt", [66], conflict: UploadConflict.Revision);
        await third.PutAsync("Eigenes.txt", [67]);
        var instance = await first.Get<SourceService>().InstanceAsync(first.System);
        var manifest = await third.Get<FeedService>().ManifestAsync(await PartnerAsync(third));
        Assert.Equal([instance, await pair.Target.Get<SourceService>().InstanceAsync(pair.Target.System)], manifest.Files.Single(f => f.Name == "a.txt").Revision.Via);

        // Der Erste holt vom Dritten, nach Zeitplan und mit „Quelle geht vor“.
        var back = await ServerPair.StartAsync(kind, third);
        await using var again = back.Target;
        await again.PutAsync("Versand/a.txt", [66]);
        await again.Get<SourceService>().InstanceAsync(again.System);
        await again.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_instance SET id = @instance", new { instance }));
        await back.AddSourceAsync(new SyncDefinition { OnConflict = ConflictPolicy.Take, Protect = false, Schedule = new SyncSchedule { Kind = ScheduleKind.Interval, Minutes = 60 } });
        var run = await ScheduledAsync(back);
        Assert.Equal((SyncRunState.Done, 1), (run.State, run.Total));
        Assert.Equal([66], await back.ContentAsync("Versand/a.txt"));
        Assert.Equal([67], await back.ContentAsync("Eigenes.txt"));
    }

    [DbTheory]
    public async Task A_file_over_the_limit_is_refused_before_it_is_fetched(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        await pair.Source.PutAsync("klein.txt", [65]);
        await pair.Source.PutAsync("groß.txt", [66]);
        var source = await pair.AddSourceAsync();
        pair.Line.Change = Manifest(m => m["files"]!.AsArray().Single(f => (string)f!["name"]! == "groß.txt")!["revision"]!["size"] = 1_500_000_000);
        var run = await pair.PreviewAsync(source);
        var entry = (await pair.EntriesAsync(run)).Single(e => e.Name == "groß.txt");
        Assert.Equal((SyncItemState.Failed, LibraryErrors.FileTooLarge.Code), (entry.State, entry.Error!.Code));
        Assert.Equal((2, 1, 1), (run.Total, run.Failed, (int)run.Bytes));
        pair.Line.Requests.Clear();
        await pair.Runs.StartAsync(pair.Target.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Partial);
        Assert.Equal((1, 1), (run.Done, run.Failed));
        Assert.Single(pair.Line.Requests, p => p.Contains("/content/"));

        // Auch ein fortgesetzter Lauf holt es nicht.
        pair.Line.Requests.Clear();
        await pair.Runs.ResumeAsync(pair.Target.System, run.Id);
        await pair.WaitAsync(run.Id, SyncRunState.Partial);
        Assert.DoesNotContain(pair.Line.Requests, p => p.Contains("/content/"));
    }

    [DbTheory]
    public async Task The_instance_has_one_id_that_every_node_knows_at_once(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        // Zwei Knoten, dieselbe Datenbank: je ein eigener Dienst, der sich nichts merken darf.
        var nodes = Enumerable.Range(0, 6).Select(_ => new ExchangeInstance(server.Db, server.Get<Clock>())).ToList();
        var ids = await Task.WhenAll(nodes.Select(n => n.IdAsync()));
        Assert.Single(ids.Distinct());
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM exchange_instance")));
        await server.Get<SourceService>().RenewInstanceAsync(server.System);
        var renewed = await nodes[0].IdAsync();
        Assert.NotEqual(ids[0], renewed);
        Assert.All(await Task.WhenAll(nodes.Select(n => n.IdAsync())), id => Assert.Equal(renewed, id));
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM exchange_instance")));
        await Assert.ThrowsAnyAsync<Exception>(() => server.Db.WriteAsync(tx => tx.ExecuteAsync("INSERT INTO exchange_instance (id, created_at) VALUES (@id, 1)", new { id = Ids.New() })));
    }

    [DbTheory]
    public async Task A_limited_partner_learns_no_paths_outside_its_folders(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var shown = await server.PutAsync("Versand/Paket.plakette", Samples.Template("a"));
        var hidden = await server.PutAsync("Kunden/Firma X/Sondervertrag.plakette", Samples.Template("b"));
        var folder = await server.FolderAsync("Kunden/Firma X");
        await server.Get<WebAppService>().CreateAsync(server.System, new WebAppInput
        {
            Name = "Drucken", Draft = new WebAppDefinition { Sources = [new WebAppSource(WebAppSourceKind.File, shown.Id), new WebAppSource(WebAppSourceKind.File, hidden.Id), new WebAppSource(WebAppSourceKind.Folder, folder)] },
        });
        await server.Get<AutomationService>().CreateAsync(server.System, new AutomationInput
        {
            Name = "Aufträge", Definition = new AutomationDefinition
            {
                Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() },
                Steps = [.. new[] { "Versand/Paket", "Kunden/Firma X/Sondervertrag", "Kunden/Firma Y/weg.plakette" }.Select(p => new PrintStep { Template = new ValueRule { Source = p }, Printer = new ValueRule { Source = "Halle" } })],
            },
        });
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE webapps_apps SET published = draft");
            await tx.ExecuteAsync("UPDATE automation_automations SET active = draft");
        });
        var parts = new ExchangeParts { WebApps = true, Automations = true };
        var feed = server.Get<FeedService>();
        var limited = await feed.ManifestAsync(await PartnerAsync(server, parts, await server.FolderAsync("Versand")));
        var text = SetzereiJson.Write(limited);
        Assert.DoesNotContain("Kunden", text);
        Assert.DoesNotContain("Firma Y", text);
        var uses = limited.Objects.SelectMany(o => o.Uses).Select(u => u.Name).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(["Sondervertrag.plakette", "Versand/Paket.plakette"], uses.Where(u => u.EndsWith(".plakette", StringComparison.Ordinal)));
        Assert.Contains("Versand/Paket", text);

        // Wer alles sieht, sieht auch die Wege; und der Stand ist derselbe.
        var full = await feed.ManifestAsync(await PartnerAsync(server, parts));
        Assert.Contains("Kunden/Firma X/Sondervertrag", SetzereiJson.Write(full));
        Assert.Equal(full.Objects.Select(o => o.Hash), limited.Objects.Select(o => o.Hash));
    }

    [DbTheory]
    public async Task An_object_and_its_record_are_written_together(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var (from, to) = (pair.Source, pair.Target);
        await from.Get<GlobalVariableService>().CreateAsync(from.System, new VariableInput { Name = "Firma", Value = "Muster GmbH" });
        await from.Get<ConnectionService>().CreateAsync(from.System, new ConnectionInput
        {
            Name = "Artikel", Kind = Plakette.Core.Data.DatabaseKind.Csv, Targets = new[] { new ConnectionTargetInput { File = (await from.PutAsync("Daten/artikel.csv", Samples.Text("nr;name\n1;Mutter\n"))).Id } },
        });
        await from.Get<WebAppService>().CreateAsync(from.System, new WebAppInput { Name = "Wareneingang", Draft = new WebAppDefinition() });
        await from.Get<AutomationService>().CreateAsync(from.System, new AutomationInput { Name = "Aufträge", Definition = new AutomationDefinition { Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() } } });
        await from.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE webapps_apps SET published = draft");
            await tx.ExecuteAsync("UPDATE automation_automations SET active = draft");
        });
        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source); // zuerst die Datei, auf die sich die Verbindung stützt
        source = await pair.Sources.GetAsync(to.System, source.Id);
        source = await pair.Sources.UpdateAsync(to.System, source.Id, new SourceInput { Definition = new SyncDefinition { Parts = new ExchangeParts { WebApps = true, Automations = true, Variables = true, Connections = true } } }, source.Version);
        var run = await pair.PreviewAsync(source);

        // Der Vermerk lässt sich nicht schreiben: Dann entsteht auch der Gegenstand nicht.
        await to.Db.WriteAsync(tx => tx.ExecuteAsync("ALTER TABLE exchange_items RENAME COLUMN synced_at TO synced_away"));
        await pair.Runs.StartAsync(to.System, run.Id);
        run = await pair.WaitAsync(run.Id, SyncRunState.Partial);
        Assert.Equal(4, run.Failed);
        await to.Db.WriteAsync(tx => tx.ExecuteAsync("ALTER TABLE exchange_items RENAME COLUMN synced_away TO synced_at"));
        Assert.Equal(0, await CountAsync());
        await pair.Runs.ResumeAsync(to.System, run.Id);
        await pair.WaitAsync(run.Id, SyncRunState.Done);
        Assert.Equal(4, await CountAsync());
        Assert.Equal(0, (await pair.PreviewAsync(await pair.Sources.GetAsync(to.System, run.Source.Id))).Total);

        Task<int> CountAsync() => to.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT (SELECT COUNT(*) FROM webapps_apps) + (SELECT COUNT(*) FROM automation_automations) + (SELECT COUNT(*) FROM variables_globals) + (SELECT COUNT(*) FROM variables_connections)"));
    }

    // ---- Helfer ----

    /// <summary>Lässt die Zeit bis zum nächsten Termin vergehen und wartet auf den Lauf.</summary>
    private static async Task<SyncRunItem> ScheduledAsync(ServerPair pair)
    {
        pair.Target.Time.Advance(TimeSpan.FromMinutes(61));
        for (var i = 0; i < 1000; i++)
        {
            await Task.Delay(20);
            var run = (await pair.Runs.ListAsync(pair.Target.System, new ListQuery { Limit = 5 })).Items.FirstOrDefault(r => r.Occasion == SyncOccasion.Schedule);
            if (run is { State: SyncRunState.Done or SyncRunState.Partial or SyncRunState.Failed }) return run;
        }
        throw new TimeoutException("Kein Lauf nach Zeitplan.");
    }

    private static async Task<PartnerRow> PartnerAsync(SetzereiFixture server, ExchangeParts? parts = null, params string[] folders)
    {
        var partners = server.Get<PartnerService>();
        var created = await partners.CreateAsync(server.System, new PartnerInput { Name = "Partner " + Ids.New(), Parts = parts ?? new ExchangeParts(), FolderIds = new Optional<IReadOnlyList<string>?>(folders.Length == 0 ? null : folders, true) });
        return await partners.AuthenticateAsync(created.Key, "127.0.0.1", "Test");
    }

    /// <summary>Ändert das Verzeichnis der Quelle auf dem Weg.</summary>
    private static Func<string, byte[], byte[]> Manifest(Action<JsonObject> change) => (path, bytes) =>
    {
        if (!path.EndsWith("/manifest", StringComparison.Ordinal)) return bytes;
        var manifest = JsonNode.Parse(bytes)!.AsObject();
        change(manifest);
        return Encoding.UTF8.GetBytes(manifest.ToJsonString());
    };
}
