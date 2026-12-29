// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Printers;

/// <summary>Druckergruppen, Suche, Prüfung der Verbindung, Import und Export.</summary>
public sealed class PrinterSetupTests
{
    [DbTheory]
    public async Task Groups_form_a_tree_without_circles(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        async Task<string> Add(string name, string? parentId) => (string)(await admin.PostAsync("/printer-groups", new { name, parentId }).Ok(HttpStatusCode.Created))["id"]!;
        var werk = await Add("Werk", null);
        var halle = await Add("Halle", werk);
        var linie = await Add("Linie", halle);
        await Add("Linie", werk); // gleicher Name an anderer Stelle ist erlaubt
        await admin.PostAsync("/printer-groups", new { name = "LINIE", parentId = halle }).Fails(CommonErrors.NameTaken);
        Assert.Equal(["printers.groupCycle"], (await admin.PatchAsync($"/printer-groups/{werk}", new { parentId = linie, version = 1 }).Fails(CommonErrors.Invalid)).FieldErrors("parentId"));
        Assert.Equal(["printers.groupCycle"], (await admin.PatchAsync($"/printer-groups/{werk}", new { parentId = werk, version = 1 }).Fails(CommonErrors.Invalid)).FieldErrors("parentId"));
        Assert.Equal(["printers.groupNameSlash"], (await admin.PostAsync("/printer-groups", new { name = "A/B" }).Fails(CommonErrors.Invalid)).FieldErrors("name"));

        var printer = await server.AddPrinterAsync("A", groupId: linie);
        var list = (await admin.GetAsync("/printer-groups").Ok())["items"]!.AsArray();
        Assert.Equal(["Werk", "Werk/Halle", "Werk/Halle/Linie", "Werk/Linie"], list.Select(g => string.Join('/', g!["path"]!.AsArray().Select(p => (string)p!))));
        Assert.Equal([1, 1, 1, 0], list.Select(g => (int)g!["counts"]!["total"]!));
        Assert.Equal([0, 0, 1, 0], list.Select(g => (int)g!["printerCount"]!));

        await admin.DeleteAsync($"/printer-groups/{linie}?version=1").Fails(PrinterErrors.GroupNotEmpty);
        await admin.DeleteAsync($"/printer-groups/{halle}?version=1&moveContents=true").Fails(CommonErrors.NameTaken); // „Linie“ gibt es oben schon
        await admin.DeleteAsync($"/printer-groups/{linie}?version=1&moveContents=true").Ok(HttpStatusCode.NoContent);
        Assert.Equal("Halle", (string)(await admin.GetAsync($"/printers/{printer.Id}").Ok())["group"]!["name"]!);
    }

    [DbTheory]
    public async Task Moving_a_group_moves_the_inherited_rights(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var (nord, sued) = (await server.AddPrinterGroupAsync("Nord"), await server.AddPrinterGroupAsync("Süd"));
        var linie = await server.AddPrinterGroupAsync("Linie", nord);
        await server.AddPrinterAsync("A", groupId: linie);
        var viewer = await server.SignInForGroupsAsync([], (sued, [PrinterRight.See]));
        Assert.Empty((await viewer.GetAsync("/printers").Ok()).Names());
        await server.Get<PrinterGroupService>().UpdateAsync(server.System, linie, new PrinterGroupInput { ParentId = sued }, 1);
        Assert.Equal(["A"], (await viewer.GetAsync("/printers").Ok()).Names());

        // Nur wer beide Orte verwaltet, darf verschieben: Sonst verschaffte man sich oder anderen Rechte.
        var manager = await server.SignInForGroupsAsync([Permissions.PrintersManageGroups], (sued, [PrinterRight.Manage]));
        Assert.Equal(["common.unknownReference"], (await manager.PatchAsync($"/printer-groups/{linie}", new { parentId = nord, version = 2 }).Fails(CommonErrors.Invalid)).FieldErrors("parentId"));
        Assert.Equal(["printers.parentRequired"], (await manager.PostAsync("/printer-groups", new { name = "Neu" }).Fails(CommonErrors.Invalid)).FieldErrors("parentId"));
        var created = await manager.PostAsync("/printer-groups", new { name = "Neu", parentId = sued }).Ok(HttpStatusCode.Created);
        Assert.Contains("manage", created["rights"]!.AsArray().Select(r => (string)r!));
    }

    [Theory]
    [InlineData("192.168.4.17", 24, "192.168.4.0/24")]
    [InlineData("192.168.4.17", 28, "192.168.4.16/28")]
    [InlineData("10.20.30.40", 8, "10.20.30.0/24")]
    [InlineData("172.31.255.9", 16, "172.31.255.0/24")]
    [InlineData("172.32.0.9", 24, null)]
    [InlineData("127.0.0.1", 8, null)]
    [InlineData("169.254.7.7", 16, null)]
    [InlineData("203.0.113.5", 24, null)]
    [InlineData("10.0.0.1", 32, null)]
    public void Suggested_network_is_small_and_private(string address, int prefix, string? expected) =>
        Assert.Equal(expected, PrinterDiscoveryService.Around(IPAddress.Parse(address), prefix)?.ToString());

    [Fact]
    public async Task Networks_of_the_server_are_only_suggested_and_only_to_who_may_enter_them()
    {
        await using var server = await PrinterTestData.StartQuietAsync();
        var admin = await server.SignInAsync();
        var scope = await admin.GetAsync("/printers/discover").Ok();
        Assert.Empty(scope["networks"]!.AsArray());
        foreach (var network in scope["suggested"]!.AsArray().Select(n => (string)n!["network"]!))
        {
            Assert.True(NetworkSearch.IsSearchable(network), network);
            await admin.PostAsync("/printers/discover", new { network }).Fails(PrinterErrors.NetworkNotAllowed);
        }
        var searcher = await server.SignInWithAsync(Permissions.PrintersDiscover);
        Assert.Empty((await searcher.GetAsync("/printers/discover").Ok())["suggested"]!.AsArray());
    }

    [Fact]
    public async Task Only_entered_networks_are_searched()
    {
        await using var server = await PrinterTestData.StartQuietAsync();
        await using var known = PrinterSimulator.Start();
        await using var fresh = PrinterSimulator.Start();
        var admin = await server.SignInAsync();
        await server.AddPrinterAsync("Schon da", known.Address);
        await admin.PostAsync("/printers/discover", new { network = "127.0.0.1" }).Fails(PrinterErrors.NetworkNotAllowed);
        await server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync<PrinterDiscoverySettings>(tx, server.System.Actor, d => d with { Networks = ["127.0.0.1/32"], Ports = [$"{known.Port}", $"{fresh.Port}"], UseSnmp = false }));
        await admin.PostAsync("/printers/discover", new { network = "127.0.0.0/30" }).Fails(PrinterErrors.NetworkNotAllowed);
        Assert.Equal(["printers.networkInvalid"], (await admin.PostAsync("/printers/discover", new { network = "127.0.0.0/8" }).Fails(CommonErrors.Invalid)).FieldErrors("network"));
        Assert.Equal(1, (int)(await admin.GetAsync("/printers/discover").Ok())["networks"]![0]!["addresses"]!);

        var found = (await admin.PostAsync("/printers/discover", new { network = "127.0.0.1" }).Ok())["items"]!.AsArray();
        Assert.Equal([known.Address, fresh.Address], found.Select(f => (string)f!["address"]!));
        Assert.Equal([true, false], found.Select(f => (bool)f!["known"]!));
        Assert.Equal("Schon da", (string)found[0]!["existing"]!["name"]!);
        Assert.Empty(known.Jobs);
        Assert.Empty(fresh.Jobs);
        Assert.Contains("discovery.started", (await admin.GetAsync("/audit?filter.area=printers").Ok()).Text);
    }

    [Fact]
    public async Task A_connection_is_checked_without_printing()
    {
        await using var server = await PrinterTestData.StartQuietAsync();
        await using var device = PrinterSimulator.Start();
        var admin = await server.SignInAsync();
        var good = await admin.PostAsync("/printers/test", new { address = device.Address, language = "zpl" }).Ok();
        Assert.Equal((true, "ready"), ((bool)good["reachable"]!, (string)good["health"]!));
        device.Mode = SimulatorMode.Refuse;
        var bad = await admin.PostAsync("/printers/test", new { address = device.Address }).Ok();
        Assert.Equal((false, "offline"), ((bool)bad["reachable"]!, (string)bad["health"]!));
        Assert.Empty(device.Jobs);
        await admin.PostAsync("/printers/test", new { address = "kein gültiger name" }).Fails(CommonErrors.Invalid);
    }

    [DbTheory]
    public async Task A_table_is_checked_first_and_then_imported(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        var werk = await server.AddPrinterGroupAsync("Werk");
        await server.AddPrinterGroupAsync("Halle", werk);
        await server.AddPrinterAsync("Alt", "127.0.0.1:21001");
        const string text = """
            name;group;address;language;dpi;tags;unbekannt
            Neu 1;Werk/Halle;127.0.0.1:21002;zpl;203;"kühl, Palette";x
            Alt;;127.0.0.1:21001;zpl;300;;
            Neu 2;Gibtsnicht;127.0.0.1:21003;zpl;203;;
            neu 1;;127.0.0.1:21002;zpl;203;;
            """;
        var preview = await admin.PostAsync("/printers/import/preview", new { text }).Ok();
        Assert.Equal(["create", "error", "error", "error"], preview["rows"]!.AsArray().Select(r => (string)r!["action"]!));
        Assert.Equal(["unbekannt"], preview["ignoredColumns"]!.AsArray().Select(c => (string)c!));
        Assert.Equal("common.nameTaken", (string)preview["rows"]![1]!["errors"]!["name"]![0]!["key"]!);
        Assert.Equal("printers.groupUnknown", (string)preview["rows"]![2]!["errors"]!["group"]![0]!["key"]!);
        Assert.Equal("printers.importDuplicate", (string)preview["rows"]![3]!["errors"]!["name"]![0]!["key"]!);
        Assert.Equal(["Alt"], (await admin.GetAsync("/printers").Ok()).Names()); // Die Vorschau ändert nichts.

        var result = (await admin.PostAsync("/printers/import", new { text, updateExisting = true, lines = new[] { 2, 3 } }).Ok())["results"]!.AsArray();
        Assert.Equal(["create", "update"], result.Select(r => (string)r!["action"]!));
        var printers = (await admin.GetAsync("/printers").Ok())["items"]!.AsArray();
        Assert.Equal(["Alt", "Neu 1"], printers.Select(p => (string)p!["name"]!));
        Assert.Equal(300, (int)printers[0]!["dpi"]!);
        Assert.Equal(("Halle", 2), ((string)printers[1]!["group"]!["name"]!, printers[1]!["tags"]!.AsArray().Count));

        // Der Export passt wieder in den Import, in jeder Sprache.
        foreach (var language in ProductInfo.Languages)
        {
            var export = await admin.GetAsync($"/printers/export?language={language}").Ok();
            var again = await admin.PostAsync("/printers/import/preview", new { text = export.Text, updateExisting = true }).Ok();
            Assert.All(again["rows"]!.AsArray(), r => Assert.True("update" == (string)r!["action"]!, $"{language}: {r!.ToJsonString()}"));
            Assert.Equal(2, again["rows"]!.AsArray().Count);
            Assert.Empty(again["ignoredColumns"]!.AsArray());
        }
        await admin.GetAsync("/printers/import/template?language=de").Ok();
        await admin.PostAsync("/printers/import/preview", new { text = "a;b\n1;2" }).Fails(PrinterErrors.ImportUnreadable);
        await admin.PostAsync("/printers/import/preview", new { text = "name;address\n\"offen;1" }).Fails(PrinterErrors.ImportUnreadable);
    }

    [DbTheory]
    public async Task A_workbook_template_offers_choices_and_can_be_read_back(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        var hall = await server.AddPrinterGroupAsync("Halle", await server.AddPrinterGroupAsync("Werk"));
        foreach (var language in ProductInfo.Languages)
        {
            var template = (await admin.GetAsync($"/printers/import/template?format=xlsx&language={language}").Ok()).Bytes;
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(template));
            using var lists = new StreamReader(zip.GetEntry("xl/worksheets/sheet2.xml")!.Open());
            Assert.Contains("Werk/Halle", await lists.ReadToEndAsync());
            Assert.Empty((await admin.PostAsync("/printers/import/preview", new { workbook = template }).Ok())["rows"]!.AsArray()); // jede Überschrift ist bekannt
        }
        using var target = new MemoryStream();
        var book = await XlsxWriter.StartAsync(target, "Drucker", [new XlsxColumn("Name"), new XlsxColumn("Adresse"), new XlsxColumn("language"), new XlsxColumn("dpi"), new XlsxColumn("Gruppe")], TimeZoneInfo.Utc);
        await book.RowAsync("Neu 1", "127.0.0.1:21002", "ZPL", 203);
        await book.RowAsync("Neu 2", "127.0.0.1:21003", "ZPL", 300, "Werk");
        await book.CompleteAsync();
        var request = new { workbook = target.ToArray(), groupId = hall };
        Assert.Equal("{}{}", string.Concat((await admin.PostAsync("/printers/import/preview", request).Ok())["rows"]!.AsArray().Select(r => r!["errors"]!.ToJsonString())));
        await admin.PostAsync("/printers/import", request).Ok();
        Assert.Equal(["Halle", "Werk"], (await admin.GetAsync("/printers").Ok())["items"]!.AsArray().Select(p => (string)p!["group"]!["name"]!)); // der gemeinsame Wert gilt nur, wo die Zeile keinen hat
        await admin.PostAsync("/printers/import/preview", new { workbook = new byte[] { 1, 2, 3 } }).Fails(PrinterErrors.ImportUnreadable);
    }

    [Fact]
    public void Csv_reads_what_it_writes()
    {
        string[] values = ["=1+1", "a;b", "mit \"Zitat\"", "zwei\nZeilen", "-5", "", "'schlicht"];
        var rows = Csv.Parse(Csv.ByteOrderMark + Csv.Line(';', ["a", "b", "c", "d", "e", "f", "g"]) + Csv.Line(';', values));
        Assert.Equal([1, 2], rows.Select(r => r.Number));
        Assert.Equal(values, rows[1].Values);
        Assert.Equal(["1", "2"], Assert.Single(Csv.Parse("\r\n 1 , 2 \r\n\r\n")).Values);
        Assert.Equal(["x", "y"], Csv.Parse("x\ty")[0].Values);
        Assert.Empty(Csv.Parse(""));
    }

    [Theory]
    [InlineData(PrinterConnection.Network, "Halle-1", "Halle-1", "tcp:halle-1|9100")]
    [InlineData(PrinterConnection.Network, "[::1]:9101", "[::1]:9101", "tcp:::1|9101")]
    [InlineData(PrinterConnection.Tls, "127.0.0.1", "127.0.0.1", "tcp:127.0.0.1|9143")]
    [InlineData(PrinterConnection.Lpr, "127.0.0.1/raw", "127.0.0.1/raw", null)]
    [InlineData(PrinterConnection.Network, "http://127.0.0.1", null, null)]
    [InlineData(PrinterConnection.Network, "127.0.0.1:0", null, null)]
    [InlineData(PrinterConnection.File, "../a.zpl", null, null)]
    [InlineData(PrinterConnection.File, "a.zpl", "a.zpl", null)]
    public void Addresses_are_normalised(PrinterConnection connection, string text, string? expected, string? key)
    {
        var address = PrinterAddress.Parse(connection, text);
        Assert.Equal(expected, address?.Text, ignoreCase: true);
        if (key is not null) Assert.Equal(key, address!.Key);
    }
}
