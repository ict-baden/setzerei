// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Library;

namespace Setzerei.Tests.Library;

/// <summary>Speicherübersicht und Aufräumen von Entwürfen.</summary>
public sealed class StorageTests
{
    [DbTheory]
    public async Task Overview_names_what_occupies_space(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Versand/Halle 1/a.plakette", Samples.Template("eins"));
        await server.PutAsync("Versand/b.png", Samples.Png());
        await server.PutAsync("c.csv", Samples.Text("nr\n1\n"));
        var client = await server.SignInAsync();
        var overview = await client.GetAsync("/operations/storage").Ok();
        Assert.Equal(["Versand", null], overview["folders"]!.AsArray().Select(f => (string?)f!["name"]));
        Assert.Equal(2, (int)overview["folders"]![0]!["files"]!);
        Assert.Equal("library_revisions", (string)overview["areas"]![0]!["area"]!);
        Assert.Equal(3, overview["files"]!.AsArray().Count);
        Assert.Contains(overview["retention"]!.AsArray(), r => (string)r!["section"]! == "library.general" && (string)r["field"]! == "trashDays");
        Assert.DoesNotContain(overview["retention"]!.AsArray(), r => ((string)r!["section"]!).StartsWith("security", StringComparison.Ordinal));
        await (await server.SignInWithAsync()).GetAsync("/operations/storage").Fails(CommonErrors.Forbidden);
    }

    /// <summary>Unter Windows nennt das Verzeichnis für eine offene Datei die Länge von ihrem Öffnen, beim Protokoll des Tages also 0.</summary>
    [DbTheory]
    public async Task A_log_that_is_being_written_counts_with_its_real_length(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var client = await server.SignInAsync();
        async Task<long> LogsAsync() => (long)(await client.GetAsync("/operations/storage").Ok())["logBytes"]!;
        var before = await LogsAsync();
        var folder = server.Get<DataFolder>().Logs;
        Directory.CreateDirectory(folder);
        await using var log = new FileStream(Path.Combine(folder, "gerade offen.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        await log.WriteAsync(new byte[70_000]);
        await log.FlushAsync();
        Assert.True(await LogsAsync() >= before + 70_000);
    }

    [DbTheory]
    public async Task Cleanup_keeps_released_recent_and_needed_revisions(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind, services: s => s.AddSingleton<IRevisionUse, NeededRevisions>());
        var file = await server.PutAsync("a.plakette", Samples.Template("1"));
        for (var i = 2; i <= 6; i++) file = await server.PutAsync("a.plakette", Samples.Template(i.ToString()), conflict: UploadConflict.Revision);
        var revisions = (await server.Files().RevisionsAsync(server.System, file.Id)).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
        // Ohne Ablauf gilt jede Fassung als veröffentlicht; hier soll es nur die erste gewesen sein.
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE library_revisions SET published_at = NULL WHERE id <> @Id", new { revisions[0].Id }));
        NeededRevisions.Ids = [revisions[1].Id];
        var client = await server.SignInAsync();

        Assert.Equal(0, (int)(await client.GetAsync("/operations/storage/drafts?keep=2&days=10").Ok())["revisions"]!); // noch zu jung
        server.Time.Advance(TimeSpan.FromDays(11));
        client = await server.SignInAsync();
        var preview = await client.GetAsync("/operations/storage/drafts?keep=2&days=10").Ok();
        Assert.Equal((2, 1), ((int)preview["revisions"]!, (int)preview["inUse"]!)); // 3 und 4; 1 war freigegeben, 2 wird gebraucht, 5 und 6 bleiben
        Assert.Equal(6, (await server.Files().RevisionsAsync(server.System, file.Id)).Count);
        await client.PostAsync("/operations/storage/drafts/cleanup", new { keep = 0, days = 10 }).Fails(CommonErrors.Invalid);
        Assert.Equal(2, (int)(await client.PostAsync("/operations/storage/drafts/cleanup", new { keep = 2, days = 10 }).Ok())["revisions"]!);
        Assert.Equal(revisions.Where((_, i) => i is 0 or 1 or 4 or 5).Select(r => r.Id).Order(), (await server.Files().RevisionsAsync(server.System, file.Id)).Select(r => r.Id).Order());
    }
}

/// <summary>Meldet festgelegte Revisionen als gebraucht.</summary>
internal sealed class NeededRevisions : IRevisionUse
{
    public static IReadOnlyCollection<string> Ids { get; set; } = [];

    public Task<IReadOnlyCollection<string>> InUseAsync(DbSession session, IReadOnlyCollection<string> revisionIds) => Task.FromResult<IReadOnlyCollection<string>>([.. Ids.Intersect(revisionIds)]);
}
