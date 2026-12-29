// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Setzerei.Agent;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.Clients;
using Setzerei.Tests.Computers;
using Setzerei.Tests.Exchange;
using Setzerei.Tests.History;
using Setzerei.Tests.Operations;

namespace Setzerei.Tests.Integration;

/// <summary>Ein Testserver sagt überall, dass er einer ist: im Browser, in Mails und Webhooks, dem Agenten, Programmen und anderen Servern.</summary>
public sealed class EnvironmentTests
{
    [DbTheory]
    public async Task Whoever_talks_to_a_test_server_learns_it(DatabaseKind kind)
    {
        await using var smtp = new FakeSmtp();
        await using var target = new FakeTarget();
        await using var bench = await AgentBench.StartAsync(kind);
        var server = bench.Server;
        await server.ChangeAsync<GeneralSettings>(s => s with { EnvironmentKind = EnvironmentKind.Test, EnvironmentName = "Probe", EnvironmentColor = "#aa3300", InstanceName = "Werk Süd" });
        var admin = bench.Admin;

        // Mails und Webhooks.
        await admin.PostAsync("/mails/test", new { to = "ich@werk.example", host = "127.0.0.1", port = smtp.Port, security = "none", senderAddress = "server@werk.example" }).Ok();
        Assert.StartsWith("[Probe] ", Assert.Single(smtp.Received).Message.Subject, StringComparison.Ordinal);
        var hook = (string)(await admin.PostAsync("/webhooks", new { name = "Leitstand", url = target.Address }).Ok(HttpStatusCode.Created))["webhook"]!["id"]!;
        var rule = (string)(await admin.PostAsync("/alert-rules", new { name = "Probe", definition = new { events = new { }, webhookIds = new[] { hook }, cooldownMinutes = 60 } }).Ok())["id"]!;
        await admin.PostAsync($"/alert-rules/{rule}/test").Ok();
        await MailTests.UntilAsync(() => !target.Received.IsEmpty);
        var sent = JsonNode.Parse(target.Received.First().Body)!;
        Assert.Equal(("Werk Süd", "test", "Probe", "#aa3300"), ((string)sent["server"]!, (string)sent["environment"]!["kind"]!, (string)sent["environment"]!["name"]!, (string)sent["environment"]!["color"]!));

        // Agent: beim Verbinden und in „status“.
        var (id, code) = await bench.CreateAsync("Packplatz");
        var agent = bench.Track(await AgentRun.ConnectAsync(bench, id, code));
        Assert.Equal("Probe", (await agent.EnrollAsync(await bench.CodeAsync(id))).Environment);
        using (var link = new ServerLink(agent.Files.Connection()!, agent.Key, agent.Wire.Open(bench.Handler))) Assert.Equal("Probe", (await link.StatusAsync(null, default))!.Environment);

        // Programme mit dem Paket.
        var session = await admin.GetAsync("/client/session").Ok();
        Assert.Equal(("Werk Süd", "test", "Probe"), ((string)session["serverName"]!, (string)session["environment"]!["kind"]!, (string)session["environment"]!["name"]!));

        // In der Produktion steht nirgends etwas.
        await server.ChangeAsync<GeneralSettings>(s => s with { EnvironmentKind = EnvironmentKind.Production });
        using (var link = new ServerLink(agent.Files.Connection()!, agent.Key, agent.Wire.Open(bench.Handler))) Assert.Null((await link.StatusAsync(null, default))!.Environment);
        await admin.PostAsync("/mails/test", new { to = "ich@werk.example", host = "127.0.0.1", port = smtp.Port, security = "none", senderAddress = "server@werk.example" }).Ok();
        Assert.DoesNotContain("[", smtp.Received.Last().Message.Subject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_source_shows_its_environment_to_the_server_that_fetches()
    {
        await using var pair = await ServerPair.StartAsync();
        await pair.Source.ChangeAsync<GeneralSettings>(s => s with { EnvironmentKind = EnvironmentKind.Development, EnvironmentName = "Entwicklung Süd" });
        var source = await pair.AddSourceAsync();
        Assert.Equal((EnvironmentKind.Development, "Entwicklung Süd"), (source.Remote!.Environment.Kind, source.Remote.Environment.Name));
    }
}
