// SPDX-License-Identifier: MIT
using System.Xml.Linq;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Approval;

namespace Setzerei.Tests.Library;

/// <summary>Bericht über Vorlagen als CSV, JSON und XML.</summary>
public sealed class ReportTests
{
    private static byte[] Shipping(string text = "=Versand") => Samples.Template(text, l => Samples.Add(l, new BarcodeItem { Name = "Sendung", Content = "S-{Artikel}", Symbology = Symbology.QrCode }), 100, 50);

    [DbTheory]
    public async Task A_report_lists_labels_and_finds_equal_templates(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var first = await server.PutAsync("Versand/Paket.plakette", Shipping());
        await server.PutAsync("Versand/Alt/Paket Kopie.plakette", Shipping());
        await server.PutAsync("Versand/Regal.plakette", Samples.Template());
        await server.PutAsync("Versand/Bild.png", Samples.Png());
        var client = await server.SignInAsync();
        var folder = await server.FolderAsync("Versand");

        var json = await client.PostAsync("/library/report?format=json", new { folderIds = new[] { folder } }).Ok();
        Assert.StartsWith("application/json", json.Headers["Content-Type"], StringComparison.Ordinal);
        Assert.Matches("filename=\"?library-report-", json.Headers["Content-Disposition"]);
        var items = json["templates"]!.AsArray();
        Assert.Equal(["Versand/Alt/Paket Kopie.plakette", "Versand/Paket.plakette", "Versand/Regal.plakette"], items.Select(i => (string)i!["path"]!).Order(StringComparer.Ordinal));
        var item = items.Single(i => (string)i!["id"]! == first.Id)!;
        Assert.Equal(("1.0", 100d, 50d), ((string)item["revision"]!, (double)item["labels"]![0]!["width"]!, (double)item["labels"]![0]!["height"]!));
        Assert.Equal(("QrCode", "S-{Artikel}"), ((string)item["labels"]![0]!["barcodes"]![0]!["type"]!, (string)item["labels"]![0]!["barcodes"]![0]!["content"]!));
        Assert.Equal(("Artikel", "prompt", "4711"), ((string)item["labels"]![0]!["variables"]![0]!["name"]!, (string)item["labels"]![0]!["variables"]![0]!["type"]!, (string)item["labels"]![0]!["variables"]![0]!["default"]!));
        Assert.Equal(["Versand/Alt/Paket Kopie.plakette"], item["sameAs"]!.AsArray().Select(s => (string)s!));
        Assert.Null(item["preview"]);

        var xml = XDocument.Parse((await client.PostAsync("/library/report?format=xml", new { folderIds = new[] { "root" } }).Ok()).Text.TrimStart('\uFEFF'));
        Assert.Equal(3, xml.Root!.Elements().Count());
        Assert.Contains(xml.Descendants(), e => e.Name.LocalName == "content" && e.Value == "S-{Artikel}");

        var csv = (await client.PostAsync("/library/report?format=csv", new { fileIds = new[] { first.Id } }, ("Accept-Language", "de")).Ok()).Text.TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, csv.Length);
        Assert.StartsWith("Vorlage", csv[0], StringComparison.Ordinal);
        Assert.Contains("'=Versand", csv[1], StringComparison.Ordinal); // eine Tabelle soll daraus keine Formel machen

        var pictures = await client.PostAsync("/library/report?format=json", new { fileIds = new[] { first.Id }, previews = true }).Ok();
        Assert.StartsWith("iVBOR", (string)pictures["templates"]![0]!["preview"]!, StringComparison.Ordinal);
        await client.PostAsync("/library/report?format=pdf", new { fileIds = new[] { first.Id } }).Fails(CommonErrors.BadRequest);
        await client.PostAsync("/library/report", new { }).Fails(CommonErrors.BadRequest);
        await client.PostAsync("/library/report", new { folderIds = new[] { folder }, revision = "1.0" }).Fails(CommonErrors.BadRequest);
    }

    [DbTheory]
    public async Task A_report_shows_one_revision_and_its_way_through_approval(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var server = bench.Server;
        await bench.FolderAsync("Produktion");
        var file = (await server.PutAsync("Produktion/Schild.plakette", Samples.Template("Erster"), bench.Greta));
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        await server.PutAsync("Produktion/Schild.plakette", Samples.Template("Zweiter"), bench.Greta, UploadConflict.Revision);
        var reports = server.Get<ReportService>();

        async Task<TemplateReportItem> ReadAsync(IAccess who, string? revision = null)
        {
            var plan = await reports.PlanAsync(who, new ReportInput { FileIds = [file.Id], Revision = revision });
            await foreach (var item in reports.ReadAsync(who, plan, false, "de", default)) return item;
            throw new InvalidOperationException("Leerer Bericht");
        }

        Assert.Equal(("Zweiter", false), ((await ReadAsync(bench.Greta)).Labels[0].Texts[0].Content, (await ReadAsync(bench.Greta)).Published));
        var released = await ReadAsync(bench.Olga);
        Assert.Equal(("Erster", true), (released.Labels[0].Texts[0].Content, released.Published));
        var first = await ReadAsync(bench.Greta, file.Revision);
        Assert.Equal(2, first.Steps.Count(s => s.Revision == file.Revision && s.From is not null));
        await Assert.ThrowsAsync<ApiException>(() => ReadAsync(bench.Olga, "latest"));
    }

    [Fact]
    public async Task A_report_leaves_out_what_the_reader_may_not_open()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var hidden = await server.PutAsync("Geheim/Rezept.plakette", Samples.Template());
        await server.PutAsync("Offen/Paket.plakette", Samples.Template());
        var access = await server.AccessAsync(Samples.Reader, (await server.FolderAsync("Geheim"), [FolderRight.See]));
        var reports = server.Get<ReportService>();
        Assert.Equal(["Offen/Paket.plakette"], (await reports.PlanAsync(access, new ReportInput { FolderIds = ["root"] })).Select(p => p.Path));
        await Assert.ThrowsAsync<ApiException>(() => reports.PlanAsync(access, new ReportInput { FileIds = [hidden.Id] }));
    }
}
