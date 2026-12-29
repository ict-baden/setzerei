// SPDX-License-Identifier: MIT
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Approval;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Library;

/// <summary>Suche nach dem, was in Vorlagen steht: als Filter und als <c>feld:wert</c> im Suchfeld.</summary>
public sealed class SearchTests
{
    private static async Task<IReadOnlyList<string>> FindAsync(SetzereiFixture server, string? text = null, IAccess? access = null, params (string Field, string Condition)[] filters) =>
        [.. (await server.Files().ListAsync(access ?? server.System, new ListQuery { Text = text, Filters = [.. filters.Select(f => new ListFilter(f.Field, f.Condition))] }, new FileScope(null, true, false))).Items.Select(f => f.Name[..f.Name.IndexOf('.', StringComparison.Ordinal)])];

    private static byte[] Shipping() => Samples.Template("Zum Mond und zurück", label =>
    {
        label.Setup.Printer = new PrinterBinding { PrinterName = "Halle Nord" };
        label.Variables.Add(new CounterVariable { Name = "Karton", Description = "Laufende Kartonnummer", Start = 7 });
        Samples.Add(label, new TextItem { Name = "Fuß", Content = "Bitte trocken lagern", FontFamily = "Lagerschrift", X = 2, Y = 12 });
        Samples.Add(label, new BarcodeItem { Name = "Sendung", Content = "S-{Artikel}", Symbology = Symbology.QrCode, X = 40, Y = 2 });
    }, 100.5, 50);

    private static async Task FillAsync(SetzereiFixture server)
    {
        var id = (await server.PutAsync("Versand/Paket.plakette", Shipping())).Id;
        await server.Files().UpdateAsync(server.System, id, new FileInput { Description = "Für das Tor zwei", Tags = new Optional<IReadOnlyList<string>>(["Eilig"], true) }, null, default);
        await server.PutAsync("Lager/Regal.plakette", Samples.Template("Regal {Artikel}", l => Samples.Add(l, new BarcodeItem { Name = "Platz", Content = "Mond", Symbology = Symbology.Code128 })));
        await server.PutAsync("Lager/Liste.csv", Samples.Text("Zum Mond"));
    }

    [DbTheory]
    public async Task Fields_find_what_is_written_on_a_label(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await FillAsync(server);

        foreach (var text in new[]
        {
            "text:mond", "text:\"zum MOND und\"", "font:lagerschrift", "barcodeType:qrcode", "barcode:S-", "textName:fuß", "printer:nord", "variable:karton", "variableDescription:laufende", "variableType:counter variableDefault:7",
            "width:100,5", "width:>=100", "height:50 width:>60", "WIDTH:>99 text:trocken", "description:tor", "tag:eilig", "updatedBy:setzerei text:mond", "paket text:mond kind:template", "text:mond barcode:artikel",
        }) Assert.Equal(["Paket"], await FindAsync(server, text));
        Assert.Equal(["Regal"], await FindAsync(server, "barcode:mond"));
        Assert.Equal(["Paket", "Regal"], await FindAsync(server, "variablePrompt:artikelnummer"));
        Assert.Empty(await FindAsync(server, "text:mond barcode:mond")); // alles gilt zugleich
        Assert.Empty(await FindAsync(server, "\"text:mond\"")); // in Anführungszeichen ist es kein Feld
        Assert.Equal(["Liste", "Paket", "Regal"], await FindAsync(server, "width: text:")); // noch beim Tippen
        Assert.Equal(["Liste", "Paket", "Regal"], await FindAsync(server, "width:>="));
        Assert.Empty(await FindAsync(server, "nixda:mond"));
        Assert.Empty(await FindAsync(server, "text:50%"));

        Assert.Equal(["Paket"], await FindAsync(server, null, null, ("barcodeType", "QrCode,DataMatrix"), ("width", ">100")));
        Assert.Equal(["Regal"], await FindAsync(server, null, null, ("variableType", "!counter"), ("kind", "template")));
        await server.Files().ListAsync(server.System, new ListQuery { Filters = [new ListFilter("width", "breit")] }, new FileScope(null, true, false)).Throws(CommonErrors.BadRequest);
        await FindAsync(server, string.Join(' ', Enumerable.Range(0, 21).Select(i => $"text:w{i}"))).Throws(CommonErrors.BadRequest);
    }

    [DbTheory]
    public async Task Facets_list_the_values_that_occur(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await FillAsync(server);
        var client = await server.SignInAsync();
        async Task<string> FacetAsync(string field, string query = "") =>
            string.Join(" ", (await client.GetAsync($"/library/files/facets/{field}?deep=true{query}").Ok())["items"]!.AsArray().Select(i => $"{(string?)i!["label"] ?? (string)i["value"]!}={(long)i["count"]!}"));

        Assert.Equal("Code128=1 QrCode=1", await FacetAsync("barcodeType"));
        Assert.Equal("Code128=1", await FacetAsync("barcodeType", "&q=128"));
        Assert.Equal("Code128=1 QrCode=1", await FacetAsync("barcodeType", "&filter.barcodeType=QrCode")); // was schon gewählt ist, schränkt die Auswahl nicht ein
        Assert.Equal("QrCode=1", await FacetAsync("barcodeType", "&filter.width=>100"));
        Assert.Equal("Artikel=2 Karton=1", await FacetAsync("variable"));
        Assert.Equal("Halle Nord=1", await FacetAsync("printer"));
        Assert.Equal("Eilig=1", await FacetAsync("tag"));
        Assert.Equal("QrCode=1", await FacetAsync("barcodeType", $"&folder={await server.FolderAsync("Versand")}"));
        await client.GetAsync("/library/files/facets/name").Fails(CommonErrors.BadRequest);
    }

    [DbTheory]
    public async Task Nobody_finds_what_they_may_not_read(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await FillAsync(server);
        var versand = await server.FolderAsync("Versand");
        var outsider = await server.AccessAsync(Samples.Reader, (versand, [FolderRight.See]));
        Assert.Contains("Paket", await FindAsync(server, null, outsider));
        Assert.Empty(await FindAsync(server, "text:mond", outsider));
        Assert.Empty(await FindAsync(server, "width:>100", outsider));
        Assert.DoesNotContain("Karton", (await server.Files().FacetAsync(outsider, new ListQuery(), new FileScope(null, true, false), "variable")).Select(f => f.Value));
        Assert.Equal(["Paket"], await FindAsync(server, "tag:eilig", outsider));
    }

    [DbTheory]
    public async Task Drafts_are_found_only_by_those_who_see_them(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var server = bench.Server;
        await bench.FolderAsync("Produktion");
        var id = (await server.PutAsync("Produktion/Schild.plakette", Samples.Template("Alter Text"), bench.Greta)).Id;
        await bench.MoveAsync(bench.Greta, id, "approval");
        await bench.MoveAsync(bench.Frank, id, "released");
        await server.PutAsync("Produktion/Schild.plakette", Samples.Template("Neuer Text", width: 80), bench.Greta, UploadConflict.Revision);

        Assert.Equal(["Schild"], await FindAsync(server, "text:neuer width:80", bench.Greta));
        Assert.Empty(await FindAsync(server, "text:alter", bench.Greta));
        Assert.Empty(await FindAsync(server, "text:neuer", bench.Olga));
        Assert.Equal(["Schild"], await FindAsync(server, "text:alter width:60", bench.Olga));
        var steps = await server.Files().FacetAsync(bench.Greta, new ListQuery(), new FileScope(null, true, false), "step");
        var step = Assert.Single(steps);
        Assert.StartsWith("approval.", step.LabelKey, StringComparison.Ordinal);
        Assert.Equal(["Schild"], await FindAsync(server, null, bench.Greta, ("step", step.Value)));
        Assert.Empty(await FindAsync(server, null, bench.Olga, ("step", step.Value)));
    }

    [DbTheory]
    public async Task An_older_index_is_rebuilt(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await FillAsync(server);
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE library_contents SET layout = 1, width = 1");
            await tx.ExecuteAsync("DELETE FROM library_index");
        });
        Assert.Empty(await FindAsync(server, "text:mond"));
        await server.Get<ContentIntake>().RefreshAsync(server.Db, default);
        Assert.Equal(["Paket"], await FindAsync(server, "text:mond width:100.5"));
    }
}
