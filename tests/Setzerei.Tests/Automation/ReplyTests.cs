// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;

namespace Setzerei.Tests.Automation;

/// <summary>Rückmeldungen an das andere System.</summary>
public sealed class ReplyTests
{
    [DbTheory]
    public async Task Files_rows_and_log_entries_say_what_happened(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartWithTablesAsync(kind);
        var connection = await server.ConnectionAsync();
        server.Tables.Insert("auftrag", ("nr", "7"), ("status", "offen"));
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed) with
        {
            Reply = new ReplyDefinition
            {
                Answer = AnswerTime.Printed, Text = new AnswerText("<ok>{$labels}</ok>", "<fehler>{$error}</fehler>"), File = new FileReply { Root = server.Root, Path = "out", Name = "{Artikel}.txt", Content = "{Artikel};{$result};{$errorCode}" },
                Database = new DatabaseReply { On = ReplyOn.Success, ConnectionId = connection, Table = "auftrag", KeyColumn = "nr", KeyValue = "{Auftrag}", Values = new Dictionary<string, string> { ["status"] = "{$result}", ["etiketten"] = "{$labels}" } },
                Log = new LogReply { On = ReplyOn.Failure, Text = "Artikel {Artikel} fehlt", Details = "{$error}" },
            },
        });
        var answer = await server.SendAsync(http, """{"Artikel":"7","Auftrag":"7"}""").Ok();
        Assert.Equal("<ok>1</ok>", answer.Text);
        Assert.StartsWith("text/plain", answer.Headers["Content-Type"]);
        await AutomationServer.UntilAsync(() => server.Tables.Rows("auftrag")[0]["status"] == "done", "Zeile zurückgeschrieben");
        await AutomationServer.UntilAsync(() => File.Exists(Path.Combine(server.Root, "out", "7.txt")), "Datei geschrieben");
        Assert.Equal("7;done;", File.ReadAllText(Path.Combine(server.Root, "out", "7.txt")));

        // Ein Name aus der Eingabe kommt nie aus dem Ordner heraus.
        var wrong = await server.SendAsync(http, """{"Artikel":"../../x","Auftrag":"7"}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.Status);
        Assert.StartsWith("<fehler>", wrong.Text);
        await AutomationServer.UntilAsync(() => Directory.GetFiles(Path.Combine(server.Root, "out")).Length == 2, "zweite Datei");
        Assert.False(File.Exists(Path.Combine(server.Root, "..", "x.txt")));
        await AutomationServer.UntilAsync(async () => (await server.Admin.GetAsync("/history/events?limit=50").Ok()).Text.Contains("Artikel ../../x fehlt", StringComparison.Ordinal), "Eintrag im Verlauf");
        Assert.Equal("done", server.Tables.Rows("auftrag")[0]["status"]);
    }

    [DbTheory]
    public async Task A_webhook_gets_a_signed_report_and_is_tried_again(DatabaseKind kind)
    {
        await using var target = new FakeTarget { Status = 500 };
        await using var server = await AutomationServer.StartAsync(kind);
        var hook = await server.Admin.PostAsync("/webhooks", new { name = "Leitstand", url = target.Address }).Ok(HttpStatusCode.Created);
        var id = (string)hook["webhook"]!["id"]!;
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed) with { Reply = new ReplyDefinition { Answer = AnswerTime.Printed, Webhook = new WebhookReply { WebhookId = id } } });
        // Solange die Automatik ihn benutzt, lässt er sich nicht löschen.
        await server.Admin.DeleteAsync($"/webhooks/{id}").Fails(CommonErrors.InUse);
        var run = (string)(await server.SendAsync(http, """{"Artikel":"7"}""").Ok())["run"]!;
        await AutomationServer.UntilAsync(() => !target.Received.IsEmpty, "erster Versuch");
        target.Status = 200;
        await AutomationServer.UntilAsync(async () => (string?)(await server.Admin.GetAsync($"/automation-runs/{run}").Ok())["replies"]![0]!["error"]?["error"]?["code"] is not null, "Fehler vermerkt");
        server.Server.Time.Advance(TimeSpan.FromSeconds(30));
        await AutomationServer.UntilAsync(() => target.Received.Count == 2, "zweiter Versuch");
        Assert.All(target.Received, r => Assert.NotEmpty(r.Signature));
        var report = JsonNode.Parse(target.Received.Last().Body)!;
        Assert.Contains(run, report.ToJsonString());
        Assert.Contains("\"done\"", report.ToJsonString());
        Assert.Single(server.Device.Jobs);
    }

    [DbTheory]
    public async Task Accepted_answers_at_once_and_a_slow_print_with_202(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        server.Device.ReadDelay = TimeSpan.FromSeconds(3); // der Drucker nimmt die Daten erst später ab
        var quick = await server.ActivateAsync(server.Http(AnswerTime.Accepted), "Schnell");
        var accepted = await server.SendAsync(quick, """{"Artikel":"1"}""").Ok(HttpStatusCode.Accepted);
        Assert.Equal("printing", (string)accepted["state"]!);
        var slow = await server.ActivateAsync(server.Http() with { Reply = new ReplyDefinition { Answer = AnswerTime.Printed, TimeoutSeconds = 1 } }, "Langsam");
        await server.SendAsync(slow, """{"Artikel":"2"}""").Ok(HttpStatusCode.Accepted);
        await server.RunsAsync(quick.Id, seconds: 60);
        await server.RunsAsync(slow.Id, seconds: 60);
    }
}
