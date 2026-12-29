// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Audit;
using Setzerei.Core.Clients;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Hosting;
using Setzerei.Tests.Clients;
using Setzerei.Tests.Exchange;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Integration;

/// <summary>Sicherung und Wiederherstellung kennen Abgleich, Netzlaufwerk und Computer samt ihren Schlüsseln.</summary>
public sealed class RestoreTests
{
    [Fact]
    public async Task Syncs_devices_and_computers_go_on_after_a_restore()
    {
        await using var pair = await ServerPair.StartAsync();
        var target = pair.Target;
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template("Eins"));
        var source = await pair.AddSourceAsync();
        await pair.SyncAsync(source);
        var open = await pair.PreviewAsync(source); // eine Vorschau, die niemand mehr übernehmen soll
        await target.PutAsync("Eigenes/Paket.plakette", Samples.Template("Alt"));
        var (drive, access) = await Drive.ConnectAsync(target);
        var token = await drive.LockAsync("/Eigenes/Paket.plakette");
        await drive.PutAsync("/Eigenes/Paket.plakette", Samples.Template("in Arbeit"), ("If", $"(<{token}>)")).Ok();
        await drive.PutAsync("/Eigenes/~Hilfe.tmp", [1, 2, 3]).Ok(HttpStatusCode.Created);
        var admin = await target.SignInAsync();
        var site = (string)(await admin.PostAsync("/sites", new { name = "Werk" }).Ok(HttpStatusCode.Created))["id"]!;
        var computer = (string)(await admin.PostAsync("/computers", new { name = "Packplatz", siteId = site }).Ok(HttpStatusCode.Created))["id"]!;
        var code = (string)(await admin.PostAsync($"/computers/{computer}/code", new { }).Ok())["code"]!;
        await target.Get<PartnerService>().CreateAsync(target.System, new PartnerInput { Name = "Werk Nord" });

        var backup = await target.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: true);
        await pair.Sources.DeleteAsync(target.System, source.Id, null);
        await admin.DeleteAsync($"/computers/{computer}", ("If-Match", $"\"{(int)(await admin.GetAsync($"/computers/{computer}").Ok())["version"]!}\"")).Ok();
        await target.StopAsync();
        await BackupService.RestoreAsync(backup, new DataFolder(target.Options.DataFolder), ServerHost.Modules, target.Options, new Clock(target.Time));
        await pair.RestartTargetAsync();

        // Abgleich: Quelle, Schlüssel, Herkunft und Schutz sind wieder da, die alte Vorschau gilt nicht mehr.
        Assert.Equal(SyncRunState.Outdated, (await pair.Runs.GetAsync(target.System, open.Id)).State);
        var file = await pair.FileAsync("Versand/Adresse.plakette");
        Assert.True((await pair.Runs.OriginAsync(target.System, file.Id)).Protected);
        await pair.Source.PutAsync("Versand/Adresse.plakette", Samples.Template("Zwei"), conflict: UploadConflict.Revision);
        await pair.SyncAsync(await pair.Sources.GetAsync(target.System, source.Id));
        Assert.Equal(Samples.Template("Zwei"), await pair.ContentAsync("Versand/Adresse.plakette"));
        Assert.Equal("Werk Nord", Assert.Single((await target.Get<PartnerService>().ListAsync(target.System, new ListQuery { Limit = 10 })).Items).Name);

        // Netzlaufwerk: Alte Gerätezugänge gelten nicht mehr, sonst käme ein inzwischen entzogener zurück. Mit einem neuen ist die Arbeit
        // ausgecheckt noch da; Sperren und Hilfsdateien sind weg.
        Assert.Equal(HttpStatusCode.Unauthorized, (await new Drive(target.Anonymous(), drive.UserName, drive.Key).SendAsync("PROPFIND", "/", null, ("Depth", "1"))).Status);
        drive = await Drive.OfAsync(target, drive.UserName, (await target.Get<IAccessFactory>().ForUserAsync(access.Actor.UserId!))!);
        Assert.Equal(["Paket.plakette"], await drive.NamesAsync("/Eigenes"));
        Assert.Equal((HttpStatusCode)412, (await drive.PutAsync("/Eigenes/Paket.plakette", Samples.Template("X"), ("If", $"(<{token}>)"))).Status);
        Assert.Contains("in Arbeit", (await drive.SendAsync("GET", "/Eigenes/Paket.plakette").Ok()).Text, StringComparison.Ordinal);
        var waiting = Assert.Single((await target.Get<ClientService>().StatusAsync((await target.Get<IAccessFactory>().ForUserAsync(access.Actor.UserId!))!)).Waiting);
        Assert.Equal("Eigenes/Paket.plakette", waiting.Path);

        // Computer: Eintrag und Standort sind wieder da, ein ausgegebener Code nicht.
        admin = await target.SignInAsync();
        Assert.Equal("Werk", (string)(await admin.GetAsync($"/computers/{computer}").Ok())["site"]!["name"]!);
        Assert.Equal(0, await target.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_codes")));
        Assert.NotEmpty(code);
        Assert.True((await target.Get<AuditChain>().VerifyAsync()).Ok);
        Assert.DoesNotContain("secretsUnreadable", (await admin.GetAsync("/notices").Ok()).Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Wer eine Spalte mit Geheimnis oder Inhalt anlegt und nicht anmeldet, verlöre sie beim Schlüsselwechsel oder beim Aufräumen.</summary>
    [Fact]
    public async Task Every_secret_and_every_content_is_registered()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var columns = await server.Db.ReadAsync(r => r.QueryAsync<Column>("SELECT m.name AS table_name, c.name AS column_name FROM sqlite_master m JOIN pragma_table_info(m.name) c WHERE m.type = 'table' ORDER BY 1, 2"));
        var secrets = server.Get<IEnumerable<SecretColumn>>().Select(s => $"{s.Table}.{s.Column}").ToHashSet(StringComparer.Ordinal);
        var contents = server.Get<IEnumerable<ContentReference>>().Select(s => $"{s.Table}.{s.Column}").ToHashSet(StringComparer.Ordinal);
        Assert.Equal([], columns.Where(c => c.ColumnName.EndsWith("password", StringComparison.Ordinal) || c.ColumnName == "secret").Select(c => $"{c.TableName}.{c.ColumnName}").Except(secrets));
        // Verzeichnisse und Fingerabdrücke nennen einen Inhalt, halten ihn aber nicht; die Daten eines Auftrags am Computer hält der offene Druckauftrag.
        string[] mentions = ["library_contents.content_sha256", "library_index.content_sha256", "printers.certificate_sha256", "computer_orders.data_sha256"];
        Assert.Equal([], columns.Where(c => c.ColumnName.EndsWith("_sha256", StringComparison.Ordinal)).Select(c => $"{c.TableName}.{c.ColumnName}").Except(contents).Except(mentions));
        Assert.All(secrets.Concat(contents), s => Assert.Contains(columns, c => $"{c.TableName}.{c.ColumnName}" == s));
    }

    private sealed class Column
    {
        public string TableName { get; set; } = "";
        public string ColumnName { get; set; } = "";
    }
}
