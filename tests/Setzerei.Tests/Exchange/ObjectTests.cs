// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Setzerei.Core;
using Plakette.Core.Model;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Printers;
using Setzerei.Core.Variables;
using Setzerei.Core.WebApps;
using Setzerei.Hosting;
using Setzerei.Tests.Library;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Exchange;

/// <summary>Web-Anwendungen, Automatiken, Variablen und Verbindungen im Abgleich, mit Zuordnung von Druckern.</summary>
public sealed class ObjectTests
{
    [DbTheory]
    public async Task Objects_arrive_as_drafts_with_local_printers(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var (from, to) = (pair.Source, pair.Target);
        var template = await from.PutAsync("Versand/Artikel.plakette", Samples.Template());
        var data = await from.PutAsync("Daten/artikel.csv", Samples.Text("nr;name\n1;Mutter\n"));
        var far = await PrinterAsync(from, "Halle 3");
        var near = await PrinterAsync(to, "Rampe");
        await from.Get<ConnectionService>().CreateAsync(from.System, new ConnectionInput { Name = "Artikel", Kind = Plakette.Core.Data.DatabaseKind.Csv, Targets = new[] { new ConnectionTargetInput { File = data.Id } } });
        await from.Get<GlobalVariableService>().CreateAsync(from.System, new VariableInput { Name = "Firma", Value = "Muster GmbH" });
        var app = await from.Get<WebAppService>().CreateAsync(from.System, new WebAppInput
        {
            Name = "Wareneingang", Draft = new WebAppDefinition { Sources = [new WebAppSource(WebAppSourceKind.File, template.Id)], Printers = new WebAppPrinters { PrinterIds = [far] } },
        });
        await from.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE webapps_apps SET published = draft"));
        await from.Get<AutomationService>().CreateAsync(from.System, new AutomationInput
        {
            Name = "Aufträge", Definition = new AutomationDefinition
            {
                Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() }, Steps = [new PrintStep { Template = new ValueRule { Source = "Versand/Artikel" }, Printer = new ValueRule { Source = "Halle 3" } }],
                RunAs = new RunAsAccount(Core.Security.PrincipalKind.User, from.AdminId),
            },
        });
        await from.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE automation_automations SET active = draft"));

        var source = await pair.AddSourceAsync(new SyncDefinition { Parts = new ExchangeParts { WebApps = true, Automations = true, Variables = true, Connections = true }, TargetFolderId = await to.FolderAsync("Zentrale") });
        var run = await pair.PreviewAsync(source);
        Assert.Equal((6, 2), (run.Total, run.Waiting)); // Web-Anwendung und Automatik kennen den Drucker noch nicht
        Assert.All((await pair.EntriesAsync(run)).Where(e => e.Conflict is not null), e => Assert.Equal((SyncConflict.Unmapped, "Halle 3"), (e.Conflict, Assert.Single(e.Missing).Name)));
        var admin = await to.SignInAsync();
        var map = Assert.Single(await pair.Sources.MappingsAsync(to.System, source.Id));
        Assert.Equal(("Halle 3", null), (map.RemoteName, map.LocalId));
        await admin.PutAsync($"/sync/sources/{source.Id}/mappings", new { items = new[] { new { kind = "printer", remoteId = map.RemoteId, localId = near } } }).Ok();
        Assert.Equal(0, (await pair.Runs.GetAsync(to.System, run.Id)).Waiting);
        await pair.Runs.StartAsync(to.System, run.Id);
        await pair.WaitAsync(run.Id, SyncRunState.Done);

        var here = (await to.Get<WebAppService>().ListAsync(to.System, new ListQuery { Limit = 10 })).Items.Single();
        var detail = await to.Get<WebAppService>().GetAsync(to.System, here.Id);
        Assert.Equal((await pair.FileAsync("Zentrale/Versand/Artikel.plakette")).Id, detail.Draft.Sources[0].Id);
        Assert.Equal([near], detail.Draft.Printers.PrinterIds);
        Assert.Null(await to.Db.ReadAsync(r => r.FirstAsync<string>("SELECT published FROM webapps_apps")));
        var automation = await to.Get<AutomationService>().GetAsync(to.System, (await to.Get<AutomationService>().ListAsync(to.System, new ListQuery { Limit = 10 })).Items.Single().Id);
        Assert.Equal(("Zentrale/Versand/Artikel.plakette", "Rampe", null), (automation.Definition.Steps[0].Template.Source, automation.Definition.Steps[0].Printer!.Source, automation.Definition.RunAs));
        var connection = (await to.Get<ConnectionService>().ListAsync(to.System, new ListQuery { Limit = 10 })).Items.Single();
        Assert.Equal(("Artikel", false), (connection.Name, connection.Enabled));
        Assert.Equal("Muster GmbH", (await to.Get<GlobalVariableService>().GetAsync(to.System, "Firma")).Value);
        Assert.Equal(0, (await pair.PreviewAsync(source)).Total);

        // Beide Seiten ändern dieselbe Anwendung: hier fragt der Abgleich.
        await from.Get<WebAppService>().UpdateAsync(from.System, app.Id, new WebAppInput { Description = "neu" }, app.Version);
        await to.Get<WebAppService>().UpdateAsync(to.System, here.Id, new WebAppInput { Description = "eigene" }, detail.Version);
        run = await pair.PreviewAsync(source);
        Assert.Equal(SyncConflict.LocalChanges, Assert.Single(await pair.EntriesAsync(run)).Conflict);
        await pair.SyncAsync(source, decide: SyncDecision.Take);
        Assert.Equal("neu", (await to.Get<WebAppService>().GetAsync(to.System, here.Id)).Description);
    }

    [Fact]
    public async Task Untrusted_certificates_are_refused_until_their_fingerprint_is_entered()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var file = CertificateHolder.CreateSelfSigned(["127.0.0.1"], DateTimeOffset.UtcNow, 30);
        using var certificate = X509CertificateLoader.LoadPkcs12(file, null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        await using var app = builder.Build();
        var asked = 0;
        app.Run(context =>
        {
            Interlocked.Increment(ref asked);
            context.Response.StatusCode = 404;
            return context.Response.WriteAsync("nichts");
        });
        await app.StartAsync();
        var (url, key) = (app.Urls.Single(), "sts_" + new string('a', 60));
        var client = server.Get<FeedClient>();
        var refused = await client.HelloAsync(new FeedAddress(url, key, null)).Throws(ExchangeErrors.Certificate);
        var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(certificate.RawData));
        Assert.Equal(fingerprint, refused.Args!["fingerprint"]);
        Assert.Equal("exchange.certificate.untrusted", ((LocalizedText)refused.Args!["reason"]!).Key);
        Assert.Equal(0, asked); // der Schlüssel ging nicht hinaus
        await client.HelloAsync(new FeedAddress(url, key, fingerprint)).Throws(ExchangeErrors.NotSetzerei);
        var changed = await client.HelloAsync(new FeedAddress(url, key, new string('0', 64))).Throws(ExchangeErrors.Certificate);
        Assert.Equal("exchange.certificate.changed", ((LocalizedText)changed.Args!["reason"]!).Key);
        await app.StopAsync();
        await client.HelloAsync(new FeedAddress(url, key, fingerprint)).Throws(ExchangeErrors.Unreachable);
    }

    private static async Task<string> PrinterAsync(SetzereiFixture server, string name) =>
        (await server.Get<PrinterService>().CreateAsync(server.System, new PrinterInput { Name = name, Connection = PrinterConnection.Network, Address = new Optional<string?>("127.0.0.1:9", true), Language = PrinterLanguage.Zpl, Dpi = 203, Enabled = false })).Id;
}
