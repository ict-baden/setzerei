// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Printing;
using Setzerei.Core.Operations;
using Setzerei.Core.Reports;
using Setzerei.Core.Security;

namespace Setzerei.Tests.History;

/// <summary>Aufbewahrung, Archivdateien, Personenbezug auf Zeit.</summary>
public sealed class RetentionTests
{
    [DbTheory]
    public async Task Old_entries_move_to_a_file_and_come_back(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        var printing = new FakePrinting(server);
        var jobs = new List<string>();
        for (var i = 0; i < 3; i++) jobs.Add((await printing.PrintAsync(record: FakePrinting.Labels("Name", $"alt{i}"))).Id);
        await server.Db.WriteAsync(tx => server.Get<IEventLog>().AppendAsync(tx, new OperationalEvent("printers", "printer.warning", EventSeverity.Warning) { JobId = jobs[0] }));
        server.Time.Advance(TimeSpan.FromDays(800));
        var recent = await printing.PrintAsync(record: FakePrinting.Labels("Name", "neu"));
        await HistoryTests.SetAsync(server, "history.retention", v => v["valuesDays"] = 0);

        var admin = await server.SignInAsync();
        var preview = await admin.PostAsync("/history/retention/preview", new { value = (object?)null }).Ok();
        Assert.Equal(4, (long)preview["jobs"]!["total"]!);
        Assert.Equal(3, (long)preview["jobs"]!["affected"]!);
        Assert.Equal(1, (long)preview["events"]!["affected"]!);

        await server.Get<Retention>().RunAsync(default);
        Assert.Equal(1L, await CountAsync("history_jobs"));
        Assert.Equal(1L, await CountAsync("history_values"));
        Assert.Equal(0L, await CountAsync("history_events"));
        await admin.GetAsync($"/history/jobs/{jobs[0]}").Fails(CommonErrors.NotFound);
        var archive = Assert.Single((await admin.GetAsync("/history/archives").Ok())["items"]!.AsArray())!;
        var id = (string)archive["id"]!;
        Assert.Equal((3L, 1L, "done", 64), ((long)archive["jobs"]!, (long)archive["events"]!, (string)archive["status"]!, ((string)archive["sha256"]!).Length));

        // Die Tageszahlen bleiben: Berichte reichen weiter zurück als der Verlauf.
        Assert.Equal(4L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT CAST(SUM(jobs) AS BIGINT) FROM report_daily")));

        // Solange anderes am Archiv arbeitet: Ohne Auftrag ist nichts zu tun, ein Auftrag wartet, und nichts davon ist ein Fehler.
        var busy = await server.Get<ILeases>().TryAcquireAsync("reports.archive") ?? throw new InvalidOperationException("Archiv ist schon in Arbeit");
        await server.Get<ArchiveService>().RunRequestedAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
        await admin.PostAsync($"/history/archives/{id}/load").Ok();
        var loading = server.Get<ArchiveService>().RunRequestedAsync(default);
        await Task.Delay(200);
        Assert.False(loading.IsCompleted);
        await busy.DisposeAsync();
        await loading;
        Assert.Equal(4L, await CountAsync("history_jobs"));
        var back = await admin.GetAsync($"/history/jobs/{jobs[1]}").Ok();
        Assert.Equal(id, (string)back["job"]!["archiveId"]!);
        Assert.Equal("alt1", (string)(await admin.GetAsync($"/history/jobs/{jobs[1]}/labels").Ok())["items"]![0]!["values"]!["Name"]!);
        Assert.Single((await admin.GetAsync("/history/jobs?q=alt2").Ok())["items"]!.AsArray());
        await server.Get<Retention>().RunAsync(default); // Zurückgeholtes wird nicht gleich wieder ausgelagert
        Assert.Equal(4L, await CountAsync("history_jobs"));
        await admin.DeleteAsync($"/history/archives/{id}").Fails(HistoryErrors.ArchiveBusy);
        await admin.PostAsync($"/history/archives/{id}/unload").Ok();
        await server.Get<ArchiveService>().RunRequestedAsync(default);
        Assert.Equal(recent.Id, await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM history_jobs")));

        // Datei herunterladen, verändern, prüfen, löschen.
        await admin.PostAsync($"/history/archives/{id}/verify").Ok();
        Assert.StartsWith("SQLite format 3", (await admin.GetAsync($"/history/archives/{id}/file").Ok()).Text);
        await (await server.SignInWithAsync(Permissions.OperationsArchive)).GetAsync($"/history/archives/{id}/file").Fails(CommonErrors.Forbidden); // enthält alle Werte
        var path = Path.Combine(server.Options.DataFolder, "archive", (string)archive["name"]!);
        await using (var file = File.OpenWrite(path))
        {
            file.Seek(-10, SeekOrigin.End);
            file.WriteByte(0x55);
        }
        await admin.PostAsync($"/history/archives/{id}/verify").Fails(HistoryErrors.ArchiveDamaged);
        await admin.PostAsync($"/history/archives/{id}/load").Ok();
        await server.Get<ArchiveService>().RunRequestedAsync(default);
        Assert.Equal(1L, await CountAsync("history_jobs")); // beschädigte Dateien kommen nicht zurück
        await admin.DeleteAsync($"/history/archives/{id}").Ok();
        Assert.False(File.Exists(path));
        await admin.PostAsync($"/history/archives/{id}/verify").Fails(CommonErrors.NotFound);

        Task<long> CountAsync(string table) => server.Db.ReadAsync(r => r.ScalarAsync<long>($"SELECT COUNT(*) FROM {table}"));
    }

    /// <summary>
    /// Der Server bricht nach dem ersten Schwung ab. Dessen Einträge stehen nur noch in der Datei; nach dem Neustart, mit neuer Knotenkennung, geht der Lauf in
    /// derselben Datei weiter. Ist sie inzwischen auf einem anderen Knoten oder das Laufwerk weg, wird sie abgeschlossen, sobald sie wieder da ist.
    /// </summary>
    [DbTheory]
    public async Task An_interrupted_archive_is_finished_and_can_be_brought_back(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        await server.RestartAsync(services: WithoutTasks);
        var printing = new FakePrinting(server);
        var jobs = new List<string>();
        for (var i = 0; i < 4; i++) jobs.Add((await printing.PrintAsync(record: FakePrinting.Labels("Name", $"alt{i}"))).Id);
        server.Time.Advance(TimeSpan.FromDays(800));

        var first = await InterruptedAsync(jobs[..2]);
        await server.RestartAsync(services: WithoutTasks);
        await server.Get<Retention>().RunAsync(default);
        var admin = await server.SignInAsync();
        var archive = Assert.Single((await admin.GetAsync("/history/archives").Ok())["items"]!.AsArray())!;
        Assert.Equal((first, "done", 4L, 64), ((string)archive["id"]!, (string)archive["status"]!, (long)archive["jobs"]!, ((string)archive["sha256"]!).Length));
        await BringBackAsync(first, 4);

        // Zweiter Fall: Beim nächsten Lauf ist die Datei nicht erreichbar.
        for (var i = 0; i < 2; i++) jobs.Add((await printing.PrintAsync(record: FakePrinting.Labels("Name", $"neu{i}"))).Id);
        server.Time.Advance(TimeSpan.FromDays(800));
        admin = await server.SignInAsync();
        var second = await InterruptedAsync(jobs[4..5]);
        var path = Path.Combine(server.Options.DataFolder, "archive", (string)(await admin.GetAsync($"/history/archives/{second}").Ok())["name"]!);
        File.Move(path, path + ".weg");
        await server.Get<Retention>().RunAsync(default);
        Assert.Equal("failed", (string)(await admin.GetAsync($"/history/archives/{second}").Ok())["status"]!);
        await admin.PostAsync($"/history/archives/{second}/verify").Fails(HistoryErrors.ArchiveMissing);
        File.Move(path + ".weg", path);
        await BringBackAsync(second, 1); // ohne auf die Nacht zu warten
        Assert.Equal(("done", null, 1L), await StateAsync(second));

        // Dritter Fall: Eine zurückgespielte Sicherung kennt den Lauf nur als angefangen; der nächste Lauf holt den Abschluss nach.
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE report_archives SET status = 'running', sha256 = NULL, size = 0, jobs = 0 WHERE id = @second", new { second }));
        var bytes = await File.ReadAllBytesAsync(path);
        await server.Db.WriteAsync(tx => new ArchiveRestoreCleanup().RunAsync(tx, default));
        await HistoryTests.SetAsync(server, "history.retention", v => v["action"] = "delete");
        await server.Get<Retention>().RunAsync(default);
        Assert.Equal(("done", null, 1L), await StateAsync(second));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));

        async Task<string> InterruptedAsync(IReadOnlyList<string> ids)
        {
            var id = (await server.Get<ArchiveService>().ArchiveAsync("id {IN ids}", null, new { ids = JsonList.Of(ids) }, Actor.System(), default))!;
            var name = await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT name FROM report_archives WHERE id = @id", new { id }));
            await using (var file = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(server.Options.DataFolder, "archive", name!)};Pooling=False"))
            {
                await file.OpenAsync();
                await using var command = file.CreateCommand();
                command.CommandText = "DROP TABLE archive_info";
                await command.ExecuteNonQueryAsync();
            }
            await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE report_archives SET status = 'running', finished_at = NULL, sha256 = NULL, size = 0, from_at = NULL, to_at = NULL WHERE id = @id", new { id }));
            return id;
        }

        async Task BringBackAsync(string id, int count)
        {
            await admin.PostAsync($"/history/archives/{id}/load").Ok();
            await server.Get<ArchiveService>().RunRequestedAsync(default);
            Assert.Equal((long)count, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM history_jobs WHERE archive_id = @id", new { id })));
            await admin.PostAsync($"/history/archives/{id}/unload").Ok();
            await server.Get<ArchiveService>().RunRequestedAsync(default);
        }

        // Aufbewahrung und Zurückholen ruft der Test selbst auf; die Aufgaben im Hintergrund kämen ihm zuvor.
        static void WithoutTasks(IServiceCollection services)
        {
            foreach (var task in services.Where(d => d.ServiceType == typeof(IScheduledTask)).ToList()) services.Remove(task);
        }

        async Task<(string, string?, long)> StateAsync(string id) => (await admin.GetAsync($"/history/archives/{id}").Ok()) is var a ? ((string)a["status"]!, (string?)a["error"], (long)a["jobs"]!) : default;
    }

    [DbTheory]
    public async Task Values_go_first_and_deleting_needs_no_file(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        await HistoryTests.SetAsync(server, "history.retention", v => (v["valuesDays"], v["jobsDays"], v["action"], v["numbersDays"]) = (10, 20, "delete", 400));
        var printing = new FakePrinting(server);
        var job = await printing.PrintAsync(record: FakePrinting.Labels("Name", "x"));
        var open = await printing.PrintAsync(null, null, Setzerei.Core.Printing.PrintJobState.Waiting);
        var admin = await server.SignInAsync();
        server.Time.Advance(TimeSpan.FromDays(11));
        await server.Get<Retention>().RunAsync(default);
        admin = await server.SignInAsync();
        Assert.Equal("removed", (string)(await admin.GetAsync($"/history/jobs/{job.Id}").Ok())["values"]!);
        server.Time.Advance(TimeSpan.FromDays(10));
        await server.Get<Retention>().RunAsync(default);
        admin = await server.SignInAsync();
        await admin.GetAsync($"/history/jobs/{job.Id}").Fails(CommonErrors.NotFound);
        await admin.GetAsync($"/history/jobs/{open.Id}").Ok(); // wartet noch, gehört also nicht zum Alten
        Assert.Empty((await admin.GetAsync("/history/archives").Ok())["items"]!.AsArray());
        Assert.Contains((await admin.GetAsync("/audit?filter.action=history.cleaned").Ok())["items"]!.AsArray(), e => (long)e!["details"]!["jobs"]! == 1);
        server.Time.Advance(TimeSpan.FromDays(400));
        await server.Get<Retention>().RunAsync(default);
        Assert.Equal(0L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM report_daily")));
    }

    /// <summary>Der Archivordner bekommt den ganzen Verlauf: Ihn legt nur fest, wer die Einstellungen des Servers ändern darf.</summary>
    [DbTheory]
    public async Task The_archive_folder_needs_the_right_to_change_settings(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        var folder = Path.Combine(server.Options.DataFolder, "anderswo");
        var keeper = await HistoryTests.OperatorAsync(server, null, PrinterRight.See, Permissions.OperationsArchive);
        var state = await keeper.GetAsync("/settings/history.retention").Ok();
        Assert.Equal(Permissions.OperationsSettings, (string?)state["fields"]!.AsArray().Single(f => (string)f!["name"]! == "archiveFolder")!["permission"]);
        await keeper.PutAsync("/settings/history.retention", new { version = 0, value = new { archiveFolder = folder } }).Fails(CommonErrors.Forbidden);
        Assert.False(Directory.Exists(folder)); // auch die Schreibprobe kam nicht dran
        await keeper.PutAsync("/settings/history.retention", new { version = 0, value = new { jobsDays = 400, archiveFolder = (string?)null } }).Ok();

        var admin = await server.SignInAsync();
        await admin.PutAsync("/settings/history.retention", new { version = 1, value = new { archiveFolder = folder } }).Ok();
        Assert.True(Directory.Exists(folder));
        await keeper.PutAsync("/settings/history.retention", new { version = 2, value = new { jobsDays = 500, archiveFolder = folder } }).Ok();
        await keeper.PutAsync("/settings/history.retention", new { version = 3, value = new { archiveFolder = (string?)null } }).Fails(CommonErrors.Forbidden);
        var reset = await keeper.DeleteAsync("/settings/history.retention?version=3").Ok();
        Assert.Equal((730, folder), ((int)reset["value"]!["jobsDays"]!, (string)reset["value"]!["archiveFolder"]!));
    }

    [DbTheory]
    public async Task Names_disappear_after_their_period(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        await HistoryTests.SetAsync(server, "history.recording", v => (v["anonymizeAfterDays"], v["userReport"]) = (30, true));
        var printing = new FakePrinting(server);
        await printing.PrintAsync();
        await printing.PrintAsync(j => j with { CreatedBy = new PrincipalRef("lena", "Lena Lager", ActorKind.User) });
        server.Time.Advance(TimeSpan.FromDays(40));
        await printing.PrintAsync();
        await server.Get<Retention>().RunAsync(default);
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM history_jobs WHERE person_name IS NOT NULL")));
        // In den Tageszahlen fallen die Personen zusammen, die Summen bleiben.
        Assert.Equal((2L, 3L), await server.Db.ReadAsync(async r => (await r.ScalarAsync<long>("SELECT COUNT(*) FROM report_daily"), await r.ScalarAsync<long>("SELECT CAST(SUM(jobs) AS BIGINT) FROM report_daily"))));
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM report_daily WHERE person_name IS NOT NULL")));
    }

    /// <summary>Ein alter Auftrag ändert sich noch, am Grenztag und danach: Der Name bleibt weg, und keine Tageszahl wird negativ.</summary>
    [DbTheory]
    public async Task Removed_names_stay_removed(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        await HistoryTests.SetAsync(server, "history.recording", v => v["anonymizeAfterDays"] = 30);
        var printing = new FakePrinting(server);
        var lena = new PrincipalRef("lena", "Lena Lager", ActorKind.User);
        var job = await printing.PrintAsync(j => j with { CreatedBy = lena, OnBehalfOf = "Pia Pack" }, null, PrintJobState.Sending, PrintJobState.Unclear);
        var token = await printing.PrintAsync(j => j with { CreatedBy = new PrincipalRef("erp", "ERP", ActorKind.ApiClient), OnBehalfOf = "Pia Pack" }, null, PrintJobState.Sending, PrintJobState.Unclear);
        // Stunde für Stunde über den Grenztag: Verlauf und Zahlen verlieren den Namen immer zusammen.
        server.Time.Advance(TimeSpan.FromDays(30));
        for (var hour = 0; hour < 26; hour++)
        {
            server.Time.Advance(TimeSpan.FromHours(1));
            await server.Get<Retention>().RunAsync(default);
            Assert.Equal(await NamesAsync("history_jobs"), await NamesAsync("report_daily"));
        }
        Assert.Equal(0L, await NamesAsync("history_jobs"));
        job = await printing.MoveAsync(job with { ConfirmedBy = lena }, PrintJobState.Printed);
        await printing.MoveAsync(token with { ConfirmedBy = lena }, PrintJobState.Printed);
        Assert.Equal(0L, await NamesAsync("history_jobs"));
        Assert.Equal((0L, 2L, 0L), await server.Db.ReadAsync(async r => (await r.ScalarAsync<long>("SELECT COUNT(*) FROM history_jobs WHERE on_behalf_of IS NOT NULL OR confirmed_by IS NOT NULL"),
            await r.ScalarAsync<long>("SELECT CAST(SUM(jobs) AS BIGINT) FROM report_daily"), await r.ScalarAsync<long>("SELECT COUNT(*) FROM report_daily WHERE jobs < 0 OR labels < 0 OR errors < 0"))));
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM history_jobs WHERE person_name = 'ERP'")));

        Task<long> NamesAsync(string table) => server.Db.ReadAsync(r => r.ScalarAsync<long>($"SELECT COUNT(*) FROM {table} WHERE person_kind = 'user'"));
    }

    [DbTheory]
    public async Task An_unusable_folder_is_refused_and_nothing_is_lost(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        await new FakePrinting(server).PrintAsync();
        var folder = Path.Combine(server.Options.DataFolder, "eigen");
        Directory.CreateDirectory(folder);
        await HistoryTests.SetAsync(server, "history.retention", v => v["archiveFolder"] = folder);
        Directory.Delete(folder);
        await File.WriteAllTextAsync(folder, "keine Ablage");
        server.Time.Advance(TimeSpan.FromDays(800));
        await server.Get<Retention>().RunAsync(default).Throws(HistoryErrors.ArchiveFolder);
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM history_jobs")));
        await Assert.ThrowsAsync<ApiException>(() => HistoryTests.SetAsync(server, "history.retention", v => v["archiveFolder"] = "relativ/ordner"));
    }
}
