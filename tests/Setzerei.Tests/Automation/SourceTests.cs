// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Variables;

namespace Setzerei.Tests.Automation;

/// <summary>Jede Quelle vom Eingang der Daten bis zum Drucker.</summary>
public sealed class SourceTests
{
    [DbTheory]
    public async Task A_file_in_a_folder_becomes_labels(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        server.Drop("lieferung.csv", "Artikel;Menge\n4711;2\n4712;1\n");

        var run = Assert.Single(await server.RunsAsync(id));
        Assert.Equal(("done", "lieferung.csv", 2, 3), ((string)run["state"]!, (string)run["inputName"]!, (int)run["records"]!, (int)run["printed"]!));
        await AutomationServer.UntilAsync(() => server.Device.Labels == 3, "drei Etiketten");
        await AutomationServer.UntilAsync(() => File.Exists(Path.Combine(server.In, "done", "lieferung.csv")), "Datei im Erledigt-Ordner");
        Assert.False(File.Exists(Path.Combine(server.In, "lieferung.csv")));

        var detail = await server.DetailAsync(id);
        Assert.Equal(("running", 0, 1, 3), ((string)detail["state"]!, (int)detail["errors"]!, (int)detail["today"]!["runs"]!, (int)detail["today"]!["labels"]!));
        var full = await server.Admin.GetAsync($"/automation-runs/{(string)run["id"]!}").Ok();
        Assert.Contains("4711;2", (string)full["inputText"]!);
        Assert.Equal("4711", (string)full["jobList"]![0]!["values"]![0]!["Artikel"]!);
        var job = await server.Admin.GetAsync($"/print/jobs/{(string)full["jobList"]![0]!["jobId"]!}").Ok();
        Assert.Equal(("automation", "Test"), ((string)job["item"]!["job"]!["source"]!, (string)job["item"]!["job"]!["origin"]!["name"]!));
    }

    [DbTheory]
    public async Task An_http_input_answers_with_the_result(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var automation = await server.ActivateAsync(server.Http(AnswerTime.Printed));
        var answer = await server.SendAsync(automation, """{"Artikel":"4711"}""").Ok(HttpStatusCode.OK);
        Assert.Equal(["4711"], AutomationServer.Articles(server.Device));
        Assert.Equal("done", (string)answer["state"]!);

        await server.SendAsync((automation.Id, "sta_" + new string('x', 43)), "{}").Fails(AutomationErrors.KeyInvalid);
        await server.SendAsync((automation.Id, null), "{}").Fails(AutomationErrors.KeyInvalid);
        var wrong = await server.SendAsync(automation, """{"Artikel":"ABC"}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.Status);
        Assert.Single(server.Device.Jobs);
    }

    [DbTheory]
    public async Task A_growing_or_open_file_waits(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder(f => f with { SettleSeconds = 1 }));
        await using (var file = new FileStream(Path.Combine(server.In, "a.csv"), FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            await file.WriteAsync("Artikel;Menge\n1;1\n"u8.ToArray());
            await file.FlushAsync();
            await Task.Delay(2500);
            Assert.Empty(server.Device.Jobs);
            await file.WriteAsync("2;1\n"u8.ToArray());
        }
        await server.RunsAsync(id);
        Assert.Equal(["1", "2"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task Too_large_or_unreadable_files_fail_alone(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        await server.SettingsAsync("automation.runs", new { parallel = 4, maxInputMegabytes = 1, keepDays = 90, keepInputDays = 14 });
        server.Drop("1.csv", "Artikel;Menge\n" + new string('x', 1100 * 1024));
        server.Drop("2.csv", "Artikel;Menge\n1;viele\n");
        server.Drop("3.csv", "Artikel;Menge\n7;1\n");
        var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Order = FileOrder.Name }));
        var runs = await server.RunsAsync(id, 3);
        Assert.Equal([AutomationErrors.InputTooLarge.Code, AutomationErrors.NumberInvalid.Code, null], runs.Select(r => (string?)r["error"]?["error"]?["code"]));
        Assert.Equal(["7"], AutomationServer.Articles(server.Device));
        await AutomationServer.UntilAsync(() => Directory.Exists(Path.Combine(server.In, "failed")) && Directory.GetFiles(Path.Combine(server.In, "failed"), "*.csv").Length == 2, "beide im Fehlerordner");
    }

    [DbTheory]
    public async Task Messages_over_tcp_are_answered(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var port = AutomationServer.FreePort();
        var definition = server.Http(AnswerTime.Printed) with
        {
            Source = new SourceDefinition { Kind = SourceKind.Tcp, Tcp = new TcpSource { Port = port, End = MessageEnd.Text, Answer = true } }, Repeats = RepeatHandling.Print,
            Format = new FormatDefinition { Kind = InputFormat.Csv, HeaderRow = false, Columns = [new ColumnDefinition("Artikel")] },
            Reply = new ReplyDefinition { Answer = AnswerTime.Printed, Text = new AnswerText("OK {$labels}<CR><LF>", "NOK {$errorCode}<CR><LF>") },
        };
        var (id, _) = await server.ActivateAsync(definition);
        await AutomationServer.UntilAsync(async () =>
        {
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync("127.0.0.1", port);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }, "Port offen");
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        await stream.WriteAsync("4711\r\n47"u8.ToArray());
        Assert.Equal("OK 1", await reader.ReadLineAsync());
        // Ein neuer Name trennt niemanden, der gerade verbunden ist.
        await server.Admin.PatchAsync($"/automations/{id}", new { version = (int)(await server.DetailAsync(id))["version"]!, name = "Umbenannt" }).Ok();
        await Task.Delay(500);
        await stream.WriteAsync("12\r\nABC\r\n"u8.ToArray());
        Assert.Equal("OK 1", await reader.ReadLineAsync());
        Assert.StartsWith("NOK SET-", await reader.ReadLineAsync());
        await stream.WriteAsync("99"u8.ToArray());
        client.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal($"NOK {AutomationErrors.InputIncomplete.Code}", await reader.ReadLineAsync());
        Assert.Equal(["4711", "4712"], AutomationServer.Articles(server.Device));
        await server.RunsAsync(id, 4);
    }

    [Fact]
    public async Task One_device_cannot_occupy_the_tcp_input()
    {
        await using var server = await AutomationServer.StartAsync();
        var port = AutomationServer.FreePort();
        var (id, _) = await server.ActivateAsync(server.Http() with
        {
            Source = new SourceDefinition { Kind = SourceKind.Tcp, Tcp = new TcpSource { Port = port, End = MessageEnd.Text, EndText = "<LF>" } }, Repeats = RepeatHandling.Print,
            Format = new FormatDefinition { Kind = InputFormat.Csv, HeaderRow = false, Columns = [new ColumnDefinition("Artikel")] },
        });
        async Task<string?> StateAsync() => (string?)(await server.DetailAsync(id))["problem"]?["code"];
        var clients = new List<TcpClient>();
        async Task<TcpClient> ConnectAsync()
        {
            var client = new TcpClient();
            clients.Add(client);
            await client.ConnectAsync("127.0.0.1", port);
            return client;
        }
        static async Task<bool> IsClosedAsync(TcpClient client)
        {
            try
            {
                return await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) == 0;
            }
            catch (IOException)
            {
                return true;
            }
        }
        try
        {
            await AutomationServer.UntilAsync(async () =>
            {
                try
                {
                    await ConnectAsync();
                    return true;
                }
                catch (SocketException)
                {
                    return false;
                }
            }, "Port offen");
            var first = clients[^1];
            while (clients.Count(c => c.Connected) < TcpReader.MaxPerSender) await ConnectAsync();
            // Alle eben erst geöffnet: Die nächste wird gleich geschlossen, und die Automatik sagt es.
            Assert.True(await IsClosedAsync(await ConnectAsync()));
            await AutomationServer.UntilAsync(async () => await StateAsync() == AutomationErrors.ConnectionsFull.Code || (await server.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM history_events WHERE error LIKE '%SET-6130%'"))) > 0, "gemeldet");
            // Wer verbunden ist, sendet weiter; ist es wieder ruhig, verschwindet der Vermerk.
            await first.GetStream().WriteAsync("4711\n"u8.ToArray());
            await server.RunsAsync(id);
            await AutomationServer.UntilAsync(async () => await StateAsync() is null, "wieder ruhig");
            // Lange stille machen neuen Platz, die eben benutzte bleibt.
            await Task.Delay(TimeSpan.FromSeconds(5.5));
            await first.GetStream().WriteAsync("4712\n"u8.ToArray());
            await server.RunsAsync(id, 2);
            var late = await ConnectAsync();
            await late.GetStream().WriteAsync("4713\n"u8.ToArray());
            await server.RunsAsync(id, 3);
            await first.GetStream().WriteAsync("4714\n"u8.ToArray());
            await server.RunsAsync(id, 4);
            Assert.Equal(["4711", "4712", "4713", "4714"], AutomationServer.Articles(server.Device));
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    [DbTheory]
    public async Task A_taken_port_is_a_problem(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var taken = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        taken.Start();
        var (id, _) = await server.ActivateAsync(server.Http() with { Source = new SourceDefinition { Kind = SourceKind.Tcp, Tcp = new TcpSource { Port = ((IPEndPoint)taken.LocalEndpoint).Port, End = MessageEnd.Close } } });
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "problem", "Störung gemeldet");
        Assert.Equal(AutomationErrors.PortUnavailable.Code, (string)(await server.DetailAsync(id))["problem"]!["code"]!);
        taken.Stop();
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "running", "Störung vorbei");
    }

    [DbTheory]
    public async Task New_rows_print_once_even_after_a_restart(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        var tables = server.Tables;
        tables.Insert("auftrag", ("nr", "1"), ("artikel", "11"), ("menge", "1"));
        var definition = Rows(server, await server.ConnectionAsync(), RowSelection.Key);
        var (id, _) = await server.ActivateAsync(definition);
        // Der Bestand bleibt außen vor.
        await AutomationServer.UntilAsync(() => tables.Reads >= 3, "erste Durchgänge");
        for (var i = 2; i <= 4; i++) tables.Insert("auftrag", ("nr", $"{i}"), ("artikel", $"1{i}"), ("menge", "1"));
        await server.RunsAsync(id, 3);
        await server.RestartAsync();
        tables = server.Tables; // leere Tabellen: neu füllen
        for (var i = 1; i <= 5; i++) tables.Insert("auftrag", ("nr", $"{i}"), ("artikel", $"1{i}"), ("menge", "1"));
        await server.RunsAsync(id, 4);
        Assert.Equal(["12", "13", "14", "15"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task Flagged_rows_are_marked_and_deleted_rows_vanish(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        var connection = await server.ConnectionAsync();
        server.Tables.Insert("auftrag", ("nr", "1"), ("artikel", "11"), ("menge", "1"), ("status", null));
        server.Tables.Insert("auftrag", ("nr", "2"), ("artikel", "falsch"), ("menge", "1"), ("status", null));
        server.Tables.Insert("auftrag", ("nr", "3"), ("artikel", "13"), ("menge", "2"), ("status", "1"));
        var (id, _) = await server.ActivateAsync(Rows(server, connection, RowSelection.Flag));
        await AutomationServer.UntilAsync(() => server.Tables.Rows("auftrag").Select(r => r["status"]).SequenceEqual(["1", "9", "1"]), "Kennzeichen gesetzt");
        // Zurückgesetzt heißt: noch einmal drucken.
        await server.Server.Get<FakeTables>().WriteAsync(connection, new DataWrite { Kind = DataWriteKind.Update, Table = "auftrag", Key = new Dictionary<string, string> { ["nr"] = "1" }, Values = new Dictionary<string, string> { ["status"] = "" } });
        await server.RunsAsync(id, 3);
        Assert.Equal(["11", "11"], AutomationServer.Articles(server.Device));

        server.Tables.Insert("warteschlange", ("nr", "1"), ("artikel", "21"), ("menge", "1"));
        server.Tables.Insert("warteschlange", ("nr", "2"), ("artikel", "falsch"), ("menge", "1"));
        var (queue, _) = await server.ActivateAsync(Rows(server, connection, RowSelection.Delete, "warteschlange"), "Warteschlange");
        await server.RunsAsync(queue, 2);
        await AutomationServer.UntilAsync(() => server.Tables.Rows("warteschlange").Count == 1, "gedruckte Zeile gelöscht");
        await Task.Delay(1500);
        Assert.Equal(2, (await server.RunsAsync(queue, 2)).Count); // die gescheiterte Zeile bleibt liegen, kommt aber nicht wieder
    }

    /// <summary>
    /// Während die Quelle liest, wird eine gedruckte Zeile gekennzeichnet und ihre Ausführung quittiert: Der gelesene Stand bietet sie noch an, gedruckt
    /// werden darf sie nicht noch einmal.
    /// </summary>
    [DbTheory]
    public async Task A_row_finished_while_the_table_is_read_is_not_printed_twice(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        server.Tables.Insert("auftrag", ("nr", "1"), ("artikel", "11"), ("menge", "1"), ("status", null));
        using var reading = new ManualResetEventSlim();
        server.Tables.BeforeWrite = () => reading.Wait(TimeSpan.FromSeconds(30));
        server.Tables.AfterRead = async () =>
        {
            if (await server.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE is_open = 0 AND acknowledged = 0")) == 0) return;
            reading.Set();
            await AcknowledgedAsync(server);
        };
        var definition = Rows(server, await server.ConnectionAsync(), RowSelection.Flag);
        var (id, _) = await server.ActivateAsync(definition with { Repeats = RepeatHandling.Print });
        await AcknowledgedAsync(server);
        Assert.True(reading.IsSet, "Die Zeile wurde während des Lesens gekennzeichnet.");
        var reads = server.Tables.Reads;
        await AutomationServer.UntilAsync(() => server.Tables.Reads > reads + 1, "weiter gelesen");
        Assert.Single(await server.RunsAsync(id));
        Assert.Equal(["11"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task A_mail_finished_while_the_mailbox_is_read_is_not_printed_twice(DatabaseKind kind)
    {
        await using var mail = new FakeImap();
        await using var server = await AutomationServer.StartAsync(kind);
        mail.Deliver("erp@firma.example", "Bestellung 1", "Hallo", ("a.csv", "Artikel;Menge\n1;1\n"));
        var reading = new TaskCompletionSource();
        mail.BeforeStore = () => reading.Task; // gedruckt, aber noch ungelesen, bis die nächste Suche läuft
        mail.AfterSearch = async () =>
        {
            if (reading.Task.IsCompleted || await server.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE is_open = 0 AND acknowledged = 0")) == 0) return;
            reading.SetResult();
            await AcknowledgedAsync(server);
        };
        var definition = await server.MailAsync(mail, new MailSource { Senders = ["@firma.example"], Pattern = "*.csv" });
        var (id, _) = await server.ActivateAsync(definition with { Repeats = RepeatHandling.Print }, password: FakeImap.Password);
        await AutomationServer.UntilAsync(() => reading.Task.IsCompleted, "Mail während des Lesens gekennzeichnet", 40);
        await AcknowledgedAsync(server);
        await Task.Delay(1000);
        Assert.Single(await server.RunsAsync(id));
        Assert.Equal(1, server.Device.Labels);
    }

    private static Task AcknowledgedAsync(AutomationServer server) =>
        AutomationServer.UntilAsync(async () => await server.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE acknowledged = 1")) > 0, "Ausführung quittiert");

    [DbTheory]
    public async Task A_lost_database_is_a_problem_and_loses_no_mark(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        server.Tables.Insert("auftrag", ("nr", "1"), ("artikel", "11"), ("menge", "1"), ("status", null));
        server.Device.ReadDelay = TimeSpan.FromMilliseconds(300);
        var (id, _) = await server.ActivateAsync(Rows(server, await server.ConnectionAsync(), RowSelection.Flag));
        await AutomationServer.UntilAsync(async () => (int)(await server.DetailAsync(id))["waiting"]! == 1, "Zeile abgeholt");
        server.Tables.Down = true;
        await server.RunsAsync(id);
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "problem", "Störung gemeldet");
        server.Tables.Down = false;
        server.Server.Time.Advance(TimeSpan.FromMinutes(2));
        await AutomationServer.UntilAsync(() => server.Tables.Rows("auftrag")[0]["status"] == "1", "Kennzeichen nachgetragen");
        Assert.Equal(["11"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task A_row_that_cannot_be_found_again_is_never_printed(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        server.Tables.Insert("auftrag", ("nr", "1"), ("artikel", "11"), ("menge", "1"), ("status", null));
        server.Tables.Lost["1"] = true;
        var connection = await server.ConnectionAsync();
        var (id, _) = await server.ActivateAsync(Rows(server, connection, RowSelection.Flag));
        await ProblemAsync(server, id, AutomationErrors.RowNotFound);
        Assert.Equal(0, server.Device.Labels);
        var test = await server.Admin.PostAsync("/automations/test-source", new { definition = Rows(server, connection, RowSelection.Flag) }).Ok();
        Assert.Equal(AutomationErrors.RowNotFound.Code, (string)test["error"]!["code"]!);
        server.Tables.Lost.Clear();
        await AutomationServer.UntilAsync(() => server.Tables.Rows("auftrag")[0]["status"] == "1", "gedruckt und gekennzeichnet");
        Assert.Equal(1, server.Device.Labels);

        server.Tables.Insert("doppelt", ("nr", "5"), ("artikel", "21"), ("menge", "1"));
        server.Tables.Insert("doppelt", ("nr", "5"), ("artikel", "22"), ("menge", "1"));
        var (twice, _) = await server.ActivateAsync(Rows(server, connection, RowSelection.Delete, "doppelt"), "Doppelt");
        await ProblemAsync(server, twice, AutomationErrors.KeyNotUnique);
        Assert.Equal(1, server.Device.Labels);
        Assert.Equal(2, server.Tables.Rows("doppelt").Count);
    }

    [DbTheory]
    public async Task A_printed_row_stays_locked_until_it_can_be_marked(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        foreach (var selection in new[] { RowSelection.Flag, RowSelection.Delete })
        {
            var table = $"t{selection}";
            void Insert(string nr, string article) => server.Tables.Insert(table, ("nr", nr), ("artikel", article), ("menge", "1"), ("status", null));
            Insert("1", "31");
            var before = server.Device.Labels;
            server.Tables.BeforeWrite = () => server.Tables.Lost["1"] = true;
            var (id, _) = await server.ActivateAsync(Rows(server, await server.ConnectionAsync(table), selection, table), table);
            await ProblemAsync(server, id, AutomationErrors.RowNotFound);
            Insert("2", "32");
            var reads = server.Tables.Reads;
            await Task.Delay(1500);
            Assert.Equal(before + 1, server.Device.Labels);
            Assert.True(server.Tables.Reads - reads < 5, "Die Quelle wartet, bis die Zeile erledigt ist.");
            // Die Rückmeldung kommt nach ihrer Pause wieder dran.
            server.Tables.Lost.Clear();
            server.Server.Time.Advance(TimeSpan.FromSeconds(6));
            await AutomationServer.UntilAsync(() => server.Tables.Rows(table).All(r => r["status"] == "1"), "beide Zeilen erledigt");
            Assert.Equal(before + 2, server.Device.Labels);
            await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "running", "Störung vorbei");
        }
    }

    [DbTheory]
    public async Task A_row_somebody_else_removed_is_settled(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        server.Tables.Insert("auftrag", ("nr", "1"), ("artikel", "11"), ("menge", "1"), ("status", null));
        server.Tables.BeforeWrite = () => server.Tables.Remove("auftrag", "nr", "1");
        var (id, _) = await server.ActivateAsync(Rows(server, await server.ConnectionAsync(), RowSelection.Flag));
        var run = (string)(await server.RunsAsync(id))[0]["id"]!;
        await AutomationServer.UntilAsync(async () => (string)(await server.Admin.GetAsync($"/automation-runs/{run}").Ok())["replies"]![0]!["state"]! == "done", "Zeile gilt als erledigt");
        Assert.Equal(1, server.Device.Labels);
    }

    private static Task ProblemAsync(AutomationServer server, string id, ErrorCode error) =>
        AutomationServer.UntilAsync(async () => (string?)(await server.DetailAsync(id))["problem"]?["code"] == error.Code, $"Störung {error.Code}");

    [DbTheory]
    public async Task A_schedule_prints_on_time_and_catches_up_once(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        server.Tables.Insert("kommission", ("artikel", "1"), ("menge", "1"));
        server.Tables.Insert("kommission", ("artikel", "2"), ("menge", "1"));
        var schedule = new ScheduleSource { Kind = ScheduleKind.Interval, Minutes = 60, CatchUp = true, ConnectionId = await server.ConnectionAsync(), Table = "kommission" };
        var (id, _) = await server.ActivateAsync(server.Folder() with { Source = new SourceDefinition { Kind = SourceKind.Schedule, Schedule = schedule }, Repeats = RepeatHandling.Print });
        await AutomationServer.UntilAsync(async () => await server.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT bookmark FROM automation_automations WHERE id = @id", new { id })) is not null, "Termin geplant");
        Assert.Empty(server.Device.Jobs);

        // Fünf verpasste Termine werden ein Druck.
        await server.RestartLaterAsync(TimeSpan.FromHours(5.5), s => s.Insert("kommission", ("artikel", "3"), ("menge", "1")));
        await server.RunsAsync(id);
        await Task.Delay(500);
        Assert.Equal(["3"], AutomationServer.Articles(server.Device));
        Assert.Single(await server.RunsAsync(id));

        // Ohne Nachholen wartet er auf den nächsten Termin.
        var detail = await server.DetailAsync(id);
        await server.Admin.PatchAsync($"/automations/{id}", new { version = (int)detail["version"]!, definition = SetzereiJson.Read<AutomationDefinition>(detail["definition"]!.ToJsonString())! with { Source = new SourceDefinition { Kind = SourceKind.Schedule, Schedule = schedule with { CatchUp = false } } } }).Ok();
        await server.Admin.PostAsync($"/automations/{id}/activate", new { version = (int)(await server.DetailAsync(id))["version"]!, trial = false }).Ok();
        await Task.Delay(500);
        await server.RestartLaterAsync(TimeSpan.FromHours(3), s => s.Insert("kommission", ("artikel", "4"), ("menge", "1")));
        await Task.Delay(1000);
        Assert.Single(await server.RunsAsync(id));
    }

    [DbTheory]
    public async Task Mail_attachments_print_only_from_known_senders(DatabaseKind kind)
    {
        await using var mail = new FakeImap();
        await using var server = await AutomationServer.StartAsync(kind);
        mail.Deliver("erp@firma.example", "Bestellung 1", "Hallo", ("a.csv", "Artikel;Menge\n1;1\n"), ("bild.png", "x"), ("b.csv", "Artikel;Menge\n2;1\n"));
        mail.Deliver("fremd@anderswo.example", "Bestellung 2", "Hallo", ("c.csv", "Artikel;Menge\n3;1\n"));
        mail.Deliver("erp@firma.example", "Bestellung 3", "Hallo", ("d.csv", "Artikel;Menge\nfalsch;1\n"));
        var source = new MailSource { Senders = ["erp@firma.example"], Pattern = "*.csv", Afterwards = MailAfterwards.Move, MoveTo = "Gedruckt" };
        var (id, _) = await server.ActivateAsync(await server.MailAsync(mail, source), password: FakeImap.Password);
        var runs = await server.RunsAsync(id, 3);
        Assert.Equal(["a.csv", "b.csv", "d.csv"], runs.Select(r => (string)r["inputName"]!));
        Assert.Equal(["1", "2"], AutomationServer.Articles(server.Device));
        await AutomationServer.UntilAsync(() => mail.In("Gedruckt").Count == 1 && mail.In("INBOX").Any(m => m.Uid == 3 && m.Flags.Contains("\\Seen")), "Mails erledigt");
        Assert.DoesNotContain(mail.In("INBOX"), m => m.Uid == 2 && m.Flags.Count > 0); // fremde Mail bleibt unberührt
        Assert.DoesNotContain(FakeImap.Password, (await server.Admin.GetAsync($"/automations/{id}").Ok()).Text);
        Assert.DoesNotContain(FakeImap.Password, await server.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT active_password FROM automation_automations")));
    }

    [Fact]
    public async Task A_missing_target_folder_does_not_stop_the_mailbox()
    {
        await using var mail = new FakeImap();
        await using var server = await AutomationServer.StartAsync();
        var source = new MailSource { Senders = ["@firma.example"], Afterwards = MailAfterwards.Move, MoveTo = "Gibt es nicht" };
        mail.Deliver("erp@firma.example", "Bestellung 1", "Hallo", ("a.csv", "Artikel;Menge\n1;1\n"));
        var (id, _) = await server.ActivateAsync(await server.MailAsync(mail, source), password: FakeImap.Password);
        var run = (string)(await server.RunsAsync(id))[0]["id"]!;
        await AutomationServer.UntilAsync(async () => (string?)(await server.Admin.GetAsync($"/automation-runs/{run}").Ok())["replies"]![0]!["error"]?["error"]?["code"] == AutomationErrors.MailboxFailed.Code, "Fehler vermerkt");
        mail.Deliver("erp@firma.example", "Bestellung 2", "Hallo", ("b.csv", "Artikel;Menge\n2;1\n"));
        await server.RunsAsync(id, 2);
        Assert.Equal(["1", "2"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task A_wrong_mail_password_is_a_problem(DatabaseKind kind)
    {
        await using var mail = new FakeImap();
        await using var server = await AutomationServer.StartAsync(kind);
        var source = new MailSource { Senders = ["@firma.example"], Content = MailContent.Body };
        var (id, _) = await server.ActivateAsync(await server.MailAsync(mail, source), password: "falsch");
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "problem", "Störung gemeldet");
        var detail = await server.DetailAsync(id);
        Assert.Equal((AutomationErrors.MailboxFailed.Code, "automation.mailbox.signIn"), ((string)detail["problem"]!["code"]!, (string)detail["problem"]!["args"]!["detail"]!["key"]!));
        Assert.DoesNotContain("falsches Kennwort", detail.ToJsonString()); // Wortlaut des Mailservers
    }

    [DbTheory]
    public async Task Only_approved_mail_servers_are_contacted(DatabaseKind kind)
    {
        await using var mail = new FakeImap();
        await using var server = await AutomationServer.StartAsync(kind);
        var definition = await server.MailAsync(mail, new MailSource { Senders = ["@firma.example"] });
        await server.AccessAsync("127.0.0.1:1", $"imap.firma.example:{mail.Port}");
        var created = await server.Admin.PostAsync("/automations", new { name = "Post", definition, password = FakeImap.Password }).Ok(HttpStatusCode.Created);
        Assert.Equal("automation.mailServerNotAllowed", (string)created["problems"]!["source.mail.host"]![0]!["key"]!);
        var id = (string)created["id"]!;
        await server.Admin.PostAsync($"/automations/{id}/activate", new { version = (int)created["version"]!, trial = false }).Fails(AutomationErrors.Incomplete);
        var probe = await server.Admin.PostAsync("/automations/test-source", new { definition, automationId = id, password = FakeImap.Password });
        Assert.Contains("automation.mailServerNotAllowed", probe.Text);
        Assert.Equal(0, mail.Connections);
        // Nimmt der Verwalter einen Server weg, endet auch eine laufende Automatik daran.
        await server.AccessAsync($"127.0.0.1:{mail.Port}");
        await server.Admin.PostAsync($"/automations/{id}/activate", new { version = (int)(await server.DetailAsync(id))["version"]!, trial = false }).Ok();
        await AutomationServer.UntilAsync(() => mail.Connections > 0, "abgerufen");
        await server.AccessAsync();
        await server.Admin.PostAsync($"/automations/{id}/stop").Ok();
        await server.Admin.PostAsync($"/automations/{id}/start", new { trial = false }).Ok();
        await AutomationServer.UntilAsync(async () => (string?)(await server.DetailAsync(id))["problem"]?["code"] == AutomationErrors.MailServerNotAllowed.Code, "nicht mehr erlaubt");
    }

    /// <summary>Der Umweg über eine andere Quelle nimmt das gespeicherte Kennwort nicht zu einem anderen Mailserver mit.</summary>
    [DbTheory]
    public async Task A_mail_password_never_moves_to_another_server(DatabaseKind kind)
    {
        await using var mail = new FakeImap();
        await using var other = new FakeImap();
        await using var server = await AutomationServer.StartAsync(kind);
        var definition = await server.MailAsync(mail, new MailSource { Senders = ["@firma.example"] });
        await server.AccessAsync($"127.0.0.1:{mail.Port}", $"127.0.0.1:{other.Port}");
        var elsewhere = definition with { Source = definition.Source with { Mail = definition.Source.Mail! with { Port = other.Port } } };
        var id = (string)(await server.Admin.PostAsync("/automations", new { name = "Post", definition, password = FakeImap.Password }).Ok(HttpStatusCode.Created))["id"]!;
        await SaveAsync(elsewhere).Fails(CommonErrors.Invalid);
        Assert.NotNull((await ProbeAsync(elsewhere).Ok())["error"]);

        // Auch wenn das alte Postfach in der Beschreibung stehen bleibt: Mit der Quelle geht das Kennwort.
        await SaveAsync(definition with { Source = definition.Source with { Kind = SourceKind.Schedule, Schedule = new ScheduleSource() } }).Ok();
        Assert.False((bool)(await server.DetailAsync(id))["hasPassword"]!);
        await SaveAsync(elsewhere).Ok();
        var detail = await server.DetailAsync(id);
        Assert.False((bool)detail["hasPassword"]!);
        Assert.NotNull(detail["problems"]!["password"]);
        await ProbeAsync(elsewhere);
        Assert.DoesNotContain(FakeImap.Password, other.Passwords);

        async Task<Answer> SaveAsync(AutomationDefinition next) => await server.Admin.PatchAsync($"/automations/{id}", new { version = (int)(await server.DetailAsync(id))["version"]!, definition = next });
        Task<Answer> ProbeAsync(AutomationDefinition next) => server.Admin.PostAsync("/automations/test-source", new { definition = next, automationId = id });
    }

    [Theory]
    [InlineData("imap.example.com:993", true)]
    [InlineData("10.0.0.5:143", true)]
    [InlineData("[fd00::5]:993", true)]
    [InlineData("imap.example.com", false)]
    [InlineData("imap.example.com:0", false)]
    [InlineData("imap.example.com:70000", false)]
    [InlineData("fd00::5:993", false)]
    [InlineData("imaps://imap.example.com:993", false)]
    [InlineData("*:993", false)]
    public void Mail_servers_need_a_name_and_a_port(string entry, bool valid) => Assert.Equal(valid, MailServers.IsValid(entry));

    [Theory]
    [InlineData("GREETING")]
    [InlineData("UID SEARCH")]
    public async Task A_silent_mail_server_is_named_as_such(string silentAt)
    {
        await using var mail = new FakeImap { SilentAt = silentAt };
        await using var server = await AutomationServer.StartAsync();
        var (id, _) = await server.ActivateAsync(await server.MailAsync(mail, new MailSource { Senders = ["@firma.example"] }), password: FakeImap.Password);
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "problem", "Störung gemeldet");
        var problem = (await server.DetailAsync(id))["problem"]!;
        Assert.Equal((AutomationErrors.MailboxFailed.Code, "automation.mailbox.noAnswer", 3), ((string)problem["code"]!, (string)problem["args"]!["detail"]!["key"]!, (int)problem["args"]!["detail"]!["args"]!["seconds"]!));
        // Der Mailserver antwortet wieder: Die Automatik macht von selbst weiter.
        mail.SilentAt = null;
        mail.Deliver("erp@firma.example", "Bestellung", "Hallo", ("a.csv", "Artikel;Menge\n1;1\n"));
        await server.RunsAsync(id);
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "running", "wieder in Ordnung");
    }

    [Fact]
    public async Task A_mail_server_silent_while_settling_is_a_failed_reply()
    {
        await using var mail = new FakeImap { SilentAt = "UID STORE" };
        await using var server = await AutomationServer.StartAsync();
        mail.Deliver("erp@firma.example", "Bestellung", "Hallo", ("a.csv", "Artikel;Menge\n1;1\n"));
        var (id, _) = await server.ActivateAsync(await server.MailAsync(mail, new MailSource { Senders = ["@firma.example"] }), password: FakeImap.Password);
        var run = (string)(await server.RunsAsync(id))[0]["id"]!;
        JsonNode? error = null;
        await AutomationServer.UntilAsync(async () => (error = (await server.Admin.GetAsync($"/automation-runs/{run}").Ok())["replies"]![0]!["error"]?["error"]) is not null, "Fehler vermerkt");
        Assert.Equal((AutomationErrors.MailboxFailed.Code, "automation.mailbox.noAnswer"), ((string)error!["code"]!, (string)error["args"]!["detail"]!["key"]!));
        Assert.Equal(["1"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task Http_reads_query_values_and_respects_networks(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed) with
        {
            Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource { Networks = ["10.1.0.0/16"] } }, Format = new FormatDefinition { Kind = InputFormat.None }, Repeats = RepeatHandling.Print,
        });
        await server.SendAsync(http, "", "?Artikel=77", address: "10.2.0.1").Fails(AutomationErrors.KeyInvalid);
        await server.SendAsync(http, "", "?Artikel=77", address: "10.1.2.3").Ok();
        Assert.Equal(["77"], AutomationServer.Articles(server.Device));
        await server.Admin.PostAsync($"/automations/{http.Id}/stop").Ok();
        await server.SendAsync(http, "", "?Artikel=78", address: "10.1.2.3").Fails(AutomationErrors.NotRunning);
    }

    private static AutomationDefinition Rows(AutomationServer server, string connection, RowSelection selection, string table = "auftrag") => server.Folder() with
    {
        Source = new SourceDefinition { Kind = SourceKind.Database, Database = new DatabaseTableSource { ConnectionId = connection, Table = table, Selection = selection, KeyColumn = "nr", FlagColumn = "status", PollSeconds = 1 } }, Repeats = RepeatHandling.Print,
    };
}
