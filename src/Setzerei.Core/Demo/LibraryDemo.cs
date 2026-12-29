// SPDX-License-Identifier: MIT
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using SkiaSharp;

namespace Setzerei.Core.Demo;

/// <summary>Beispiele für die Ablage: Ordner, Vorlagen mit mehreren Fassungen, Bilder, Artikeldaten, eine Sperre und etwas im Papierkorb.</summary>
public sealed class LibraryDemo : IDemoSeeder
{
    private const string Company = "Nordhafen Feinmechanik";

    /// <inheritdoc/>
    public int Order => 100;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var anna = await context.AsAsync(DemoAccounts.Administrator, ct);
        var folders = context.Get<FolderService>();
        var files = context.Get<FileService>();
        foreach (var (path, description, tags) in new (string, string?, string[])[]
        {
            ("Versand", "Alles, was auf Pakete und Paletten kommt", ["Versand"]),
            ("Versand/International", "Sendungen mit Zollangaben", []),
            ("Lager", "Artikel, Lagerplätze und Wareneingang", []),
            ("Produktion", "Kennzeichnung ab Werk", []),
            ("Produktion/Qualitätssicherung", null, []),
            ("Kennzeichnung", "Hinweise und Warnzeichen", []),
            ("Bilder", "Logo und Zeichen für alle Vorlagen", []),
            ("Daten", "Tabellen, aus denen Vorlagen lesen", []),
            ("Archiv 2024", null, []),
        })
        {
            var tree = await folders.TreeAsync(anna, ct);
            var slash = path.LastIndexOf('/');
            await folders.CreateAsync(anna, new FolderInput
            {
                ParentId = slash < 0 ? null : tree.Items.Single(f => f.Path == path[..slash]).Id, Name = path[(slash + 1)..], Description = description,
                Tags = new Optional<IReadOnlyList<string>>(tags, true),
            }, ct);
        }
        var greta = await context.AsAsync(DemoAccounts.Designer, ct); // erst jetzt: Rechte gelten für die Ordner, die es beim Holen gibt

        async Task<string> PutAsync(string path, byte[] content, IAccess? who = null, string? comment = null)
        {
            var slash = path.LastIndexOf('/');
            var result = await files.UploadAsync(who ?? greta, new UploadInput { Path = path[..slash], Name = path[(slash + 1)..], Content = content, Comment = comment, Conflict = UploadConflict.Revision }, ct);
            return result.File.Id;
        }
        async Task DescribeAsync(string id, string description, params string[] tags) =>
            await files.UpdateAsync(greta, id, new FileInput { Description = description, Tags = new Optional<IReadOnlyList<string>>(tags, true) }, null, ct);

        await PutAsync("Bilder/Logo.png", Logo(), anna);
        await PutAsync("Bilder/Zerbrechlich.png", Fragile(), anna);
        await PutAsync("Daten/Artikel.csv", Encoding.UTF8.GetBytes(Articles), anna, "Stand Herbst");

        var shipping = await PutAsync("Versand/Versandetikett.plakette", Shipping(1), greta, "Erster Entwurf");
        await PutAsync("Versand/Versandetikett.plakette", Shipping(2), greta, "Strichcode höher, Absender ergänzt");
        await PutAsync("Versand/Versandetikett.plakette", Shipping(3), greta, "Gewicht und Packstück nach Rücksprache mit dem Versand");
        await DescribeAsync(shipping, "Paketaufkleber für den täglichen Versand im Inland", "Versand", "Paket");
        await PutAsync("Versand/Versandetikett.example.json", Encoding.UTF8.GetBytes(
            """{ "Empfänger": "Weidner Optik GmbH", "Straße": "Lindenstraße 14", "Ort": "70173 Stuttgart", "Sendung": "340212345678901235", "Gewicht": "7,4", "Packstück": "1/2" }"""));
        await DescribeAsync(await PutAsync("Versand/Palettenetikett.plakette", Pallet()), "Zwei Stück je Palette, quer aufkleben", "Versand", "Palette");
        await DescribeAsync(await PutAsync("Versand/Adressaufkleber.plakette", Address()), "Kleiner Aufkleber für Briefe und Rückläufer", "Versand");
        await PutAsync("Versand/International/Ausfuhretikett.plakette", Export(), greta, "Zolltarifnummer als Pflichtfeld");

        var article = await PutAsync("Lager/Artikeletikett.plakette", Article(false));
        await PutAsync("Lager/Artikeletikett.plakette", Article(true), greta, "Logo aus dem Bilderordner");
        await DescribeAsync(article, "Standardetikett für alle Lagerartikel", "Lager", "Artikel");
        await DescribeAsync(await PutAsync("Lager/Lagerplatz.plakette", Bin()), "Regalbeschriftung, gut lesbar aus drei Metern", "Lager");
        await DescribeAsync(await PutAsync("Lager/Artikelliste.plakette", ArticleList()), "Ein Etikett je Zeile der Artikelliste, für die Regale nach der Inventur", "Lager", "Artikel");
        var arrival = await PutAsync("Lager/Wareneingang.plakette", Arrival());
        await files.CheckOutAsync(greta, arrival, ct);

        await DescribeAsync(await PutAsync("Produktion/Typenschild.plakette", TypePlate()), "Silberne Folie, 70 × 40 mm", "Produktion");
        await PutAsync("Produktion/Seriennummer.plakette", Serial());
        var test = await PutAsync("Produktion/Qualitätssicherung/Prüfplakette.plakette", Inspection(), anna);
        await files.CheckOutAsync(await context.AsAsync(DemoAccounts.Administrator, ct), test, ct);
        await PutAsync("Kennzeichnung/Zerbrechlich.plakette", Handle());
        await PutAsync("Kennzeichnung/Regalpreis.plakette", Price());

        var old = await PutAsync("Archiv 2024/Artikeletikett alt.plakette", Broken(), anna);
        await files.BulkAsync(anna, "retire", [old], null, ct);
        var draft = await PutAsync("Lager/Inventur Entwurf.plakette", Address());
        await context.Get<TrashService>().DeleteFileAsync(greta, draft, null, ct);
    }

    // ----- Etiketten -----

    internal static byte[] Label(string name, double width, double height, Variable[] variables, params LabelItem[] items)
    {
        var label = new LabelDefinition { Name = name, Setup = new LabelSetup { WidthMm = width, HeightMm = height, Dpi = 203 } };
        label.Variables.AddRange(variables);
        for (var i = 0; i < items.Length; i++)
        {
            items[i].Id = $"item-{i + 1}"; // fest, damit der Vergleich zweier Fassungen dieselben Objekte erkennt
            if (items[i].Name.Length == 0) items[i].Name = $"{items[i] switch { BarcodeItem => "Strichcode", LineItem => "Linie", RectangleItem or EllipseItem => "Rahmen", ImageItem => "Bild", _ => "Text" }} {i + 1}";
            label.Pages[0].Items.Add(items[i]);
        }
        return Encoding.UTF8.GetBytes(LabelFile.Serialize(new LabelDocument { Labels = [label] }));
    }

    internal static PromptVariable Ask(string name, string prompt, string value, bool required = false, InputDataType type = InputDataType.Text) =>
        new() { Name = name, Prompt = prompt, DefaultValue = value, Required = required, DataType = type };

    internal static TextItem Text(double x, double y, string content, double height = 3.5, bool bold = false) => new() { X = x, Y = y, Content = content, FontHeightMm = height, Bold = bold };

    internal static LineItem Line(double x, double y, double length, double thickness = 0.4) => new() { X = x, Y = y, LengthMm = length, ThicknessMm = thickness };

    internal static RectangleItem Box(double x, double y, double width, double height, double thickness = 0.4) => new() { X = x, Y = y, WidthMm = width, HeightMm = height, ThicknessMm = thickness };

    internal static BarcodeItem Code(double x, double y, string content, double height, int module = 2, Symbology symbology = Symbology.Code128) =>
        new() { X = x, Y = y, Content = content, HeightMm = height, ModuleWidthDots = module, Symbology = symbology };

    internal static BarcodeItem Matrix(double x, double y, string content, int module, Symbology symbology = Symbology.QrCode) =>
        new() { X = x, Y = y, Content = content, ModuleWidthDots = module, Symbology = symbology, HumanReadable = HumanReadablePosition.None };

    internal static ImageItem Picture(double x, double y, double width, double height, string path) => new() { X = x, Y = y, WidthMm = width, HeightMm = height, Path = path, Fit = ImageFit.Proportional };

    private static byte[] Shipping(int version)
    {
        List<Variable> variables = [Ask("Empfänger", "Firma oder Name", "Muster AG", true), Ask("Straße", "Straße und Hausnummer", "Hauptstraße 1"), Ask("Ort", "Postleitzahl und Ort", "12345 Musterstadt"),
            new PromptVariable { Name = "Sendung", Prompt = "Sendungsnummer", DefaultValue = "340212345678901235", Required = true, Allowed = AllowedCharacters.Digits, MaxLength = 18, FixedLength = true }];
        List<LabelItem> items =
        [
            Text(6, 24, "Empfänger", 2.8), Text(6, 30, "{Empfänger}", 6.5, true), Text(6, 40, "{Straße}", 5), Text(6, 48, "{Ort}", 6.5, true),
            Line(0, 62, 100, 0.6), Text(6, 100, "Sendungsnummer", 2.8), Code(8, 107, "{Sendung}", version == 1 ? 18 : 28, 3),
        ];
        if (version >= 2) items.AddRange([Text(6, 5, Company, 4, true), Text(6, 11, "Kaistraße 8 · 20457 Hamburg", 2.8), Line(0, 18, 100, 0.6)]);
        if (version >= 3)
        {
            variables.AddRange([new PromptVariable { Name = "Gewicht", Prompt = "Gewicht in kg", DefaultValue = "1,0", DataType = InputDataType.Number, Minimum = "0,1", Maximum = "70" }, Ask("Packstück", "Packstück, z. B. 1/2", "1/1")]);
            items.AddRange([Text(6, 67, "Gewicht", 2.8), Text(6, 73, "{Gewicht} kg", 7, true), Text(40, 67, "Packstück", 2.8), Text(40, 73, "{Packstück}", 7, true), Matrix(74, 67, "{Sendung}", 6), Line(0, 94, 100, 0.6)]);
        }
        return Label("Versand", 100, 150, [.. variables], [.. items]);
    }

    private static byte[] Pallet() => Label("Palette", 148, 105, [Ask("Kunde", "Kunde", "Weidner Optik GmbH", true), Ask("Auftrag", "Auftragsnummer", "A-20817"), new CounterVariable { Name = "Palette", Start = 1, Digits = 3 }],
        Text(8, 7, Company, 4.5, true), Line(0, 16, 148, 0.8), Text(8, 21, "Kunde", 3.2), Text(8, 27, "{Kunde}", 10, true), Text(8, 44, "Auftrag", 3.2), Text(8, 50, "{Auftrag}", 8, true),
        Text(92, 44, "Palette", 3.2), Text(92, 50, "{Palette}", 8, true), Line(0, 64, 148, 0.8), Code(8, 70, "{Auftrag}-{Palette}", 22, 4));

    private static byte[] Address() => Label("Adresse", 100, 50, [Ask("Name", "Name", "Jana Petersen", true), Ask("Straße", "Straße", "Am Deich 3"), Ask("Ort", "Ort", "26721 Emden")],
        Text(5, 4, $"{Company}, Kaistraße 8, 20457 Hamburg", 2.4), Line(5, 8.5, 90, 0.2), Text(5, 14, "{Name}", 6, true), Text(5, 23, "{Straße}", 5), Text(5, 32, "{Ort}", 5));

    private static byte[] Export() => Label("Ausfuhr", 100, 100, [Ask("Empfänger", "Empfänger", "Alpenwerk Präzision AG", true), Ask("Land", "Bestimmungsland", "Schweiz", true), Ask("Tarif", "Zolltarifnummer", "9001 90 00", true), Ask("Wert", "Warenwert in EUR", "480,00", false, InputDataType.Currency)],
        Text(6, 5, "Ausfuhr / Export", 6, true), Line(0, 15, 100, 0.6), Text(6, 19, "Empfänger / Consignee", 2.8), Text(6, 25, "{Empfänger}", 5.5, true), Text(6, 37, "Land / Country", 2.8), Text(6, 43, "{Land}", 8, true),
        Line(0, 56, 100, 0.6), Text(6, 60, "Zolltarif / HS code", 2.8), Text(6, 66, "{Tarif}", 5.5, true), Text(6, 77, "Wert / Value", 2.8), Text(6, 83, "{Wert}", 5.5, true), Matrix(68, 62, "{Tarif}|{Land}", 6));

    private static byte[] Article(bool logo)
    {
        List<LabelItem> items = [Text(3, 3, "{Bezeichnung}", 4.2, true), Text(3, 10, "Artikel {Artikel}", 3), Code(4, 16, "{Artikel}", 13, 2), Text(3, 34.5, "Einheit {Einheit}", 2.6)];
        if (logo) items.Add(Picture(45, 31, 12, 7, "../Bilder/Logo.png"));
        return Label("Artikel", 60, 40, [Ask("Artikel", "Artikelnummer", "FM-10042", true), Ask("Bezeichnung", "Bezeichnung", "Kugellager 12 mm"), new PromptVariable { Name = "Einheit", Prompt = "Einheit", DefaultValue = "Stück", Choices = ["Stück", "Satz", "Meter"], ChoicesOnly = true }], [.. items]);
    }

    private static byte[] Bin() => Label("Lagerplatz", 100, 60, [Ask("Platz", "Lagerplatz", "B-07-03", true), Ask("Halle", "Halle", "2")],
        Text(6, 5, "Halle {Halle}", 4), Text(6, 12, "{Platz}", 17, true), Code(8, 35, "{Platz}", 16, 3));

    /// <summary>Liest über die Datenverbindung „Artikel“, die <see cref="VariablesDemo"/> anlegt.</summary>
    private static byte[] ArticleList()
    {
        var document = LabelFile.Deserialize(Encoding.UTF8.GetString(Label("Artikelliste", 60, 40, [], Text(3, 3, "{Artikel.Bezeichnung}", 4.2, true), Text(3, 10, "Lagerplatz {Artikel.Lagerplatz}", 3), Code(4, 16, "{Artikel.Artikel}", 13, 2))));
        document.Labels[0].Databases.Add(new DatabaseSource
        {
            Name = "Artikel", Kind = DatabaseKind.Csv, SavedSource = new DataSourceReference { Name = "Artikel" },
            Tables = [new DatabaseTable { Name = "Artikel", Fields = [.. new[] { "Artikel", "Bezeichnung", "Einheit", "Lagerplatz" }.Select(f => new DatabaseField { Name = f })] }],
        });
        return Encoding.UTF8.GetBytes(LabelFile.Serialize(document));
    }

    private static byte[] Arrival() => Label("Wareneingang", 80, 50, [Ask("Lieferant", "Lieferant", "Stahlkontor Weser", true), Ask("Menge", "Menge", "250", true, InputDataType.Integer), new DateTimeVariable { Name = "Datum", Format = "dd.MM.yyyy" }],
        Text(4, 4, "Wareneingang", 5, true), Text(52, 5, "{Datum}", 3.6), Line(0, 12, 80, 0.5), Text(4, 16, "{Lieferant}", 4.5), Text(4, 25, "Menge {Menge}", 4.5, true), Code(5, 33, "{Menge}", 9, 2));

    internal static byte[] TypePlate(bool origin = false) => Label("Typenschild", 70, 40, [Ask("Typ", "Typ", "NF-220 S", true), Ask("Baujahr", "Baujahr", "2026"), new GlobalVariableReference { Name = "Nummer", GlobalName = "Seriennummer" }],
        [Box(1, 1, 68, 38, 0.5), Picture(4, 4, 18, 9, "../Bilder/Logo.png"), Text(26, 6, Company, 2.6, true), Text(4, 17, "Typ", 2.4), Text(4, 20.5, "{Typ}", 5, true), Text(4, 28, "Baujahr {Baujahr}", 3), Text(4, 33, "Nr. {Nummer}", 3), Matrix(48, 17, "{Typ}|{Nummer}", 5, Symbology.DataMatrix),
        .. origin ? new LabelItem[] { Text(26, 11, "Hergestellt in Deutschland", 2.4) } : []]);

    internal static byte[] Serial(double height = 7) => Label("Seriennummer", 50, 25, [new CounterVariable { Name = "Nummer", Start = 100120, Digits = 8, PromptForStart = true, RememberLastValue = true }],
        Text(3, 2.5, "Seriennummer", 2.6), Text(3, 6.5, "SN {Nummer}", 3.6, true), Code(4, 12, "{Nummer}", height, 2));

    private static byte[] Inspection() => Label("Prüfplakette", 40, 40, [Ask("Monat", "Nächste Prüfung, Monat", "06"), Ask("Jahr", "Jahr", "27"), Ask("Prüfer", "Kürzel", "FS", true)],
        new EllipseItem { X = 1, Y = 1, WidthMm = 38, HeightMm = 38, ThicknessMm = 1 }, Text(9, 8, "Nächste Prüfung", 3), Text(8, 13.5, "{Monat}/{Jahr}", 8.5, true), Text(13, 26, "Prüfer {Prüfer}", 3));

    private static byte[] Handle() => Label("Zerbrechlich", 100, 70, [], Picture(6, 8, 34, 52, "../Bilder/Zerbrechlich.png"), Text(46, 20, "Vorsicht", 9, true), Text(46, 33, "Zerbrechlich", 7), Text(46, 43, "Fragile", 7));

    internal static byte[] Price(double height = 9) => Label("Regalpreis", 70, 38, [Ask("Bezeichnung", "Bezeichnung", "Schraubendreher-Satz, 6-teilig"), Ask("Preis", "Preis in EUR", "24,90", true, InputDataType.Currency), Ask("EAN", "EAN ohne Prüfziffer", "400638133393", true)],
        Text(3, 3, "{Bezeichnung}", 3.4), Text(3, 10, "{Preis}", height, true), Code(5, 22, "{EAN}", 9, 2, Symbology.Ean13));

    private static byte[] Broken() => Label("Artikel", 60, 40, [Ask("Artikel", "Artikelnummer", "FM-10042")], Text(3, 4, "Artikel {Artikel}", 4, true), Picture(34, 14, 22, 20, "../Bilder/Logo 2019.png"), Code(4, 16, "{Artikel}", 13, 1));

    // ----- Bilder und Daten -----

    private static byte[] Draw(int width, int height, Action<SKCanvas, SKPaint> draw)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true, StrokeWidth = 18, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        canvas.Clear(SKColors.White);
        draw(canvas, paint);
        canvas.Flush();
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Erfundenes Firmenzeichen: Zahnrad über zwei Wellen.</summary>
    private static byte[] Logo() => Draw(480, 240, (canvas, paint) =>
    {
        for (var i = 0; i < 8; i++)
        {
            canvas.Save();
            canvas.RotateDegrees(i * 45, 120, 120);
            canvas.DrawRect(102, 14, 36, 40, paint);
            canvas.Restore();
        }
        canvas.DrawCircle(120, 120, 78, paint);
        paint.Color = SKColors.White;
        canvas.DrawCircle(120, 120, 34, paint);
        paint.Color = SKColors.Black;
        paint.Style = SKPaintStyle.Stroke;
        foreach (var y in new[] { 86, 154 })
        {
            using var wave = new SKPath();
            wave.MoveTo(236, y);
            wave.CubicTo(276, y - 50, 306, y + 50, 346, y);
            wave.CubicTo(386, y - 50, 416, y + 50, 456, y);
            canvas.DrawPath(wave, paint);
        }
    });

    /// <summary>Glas mit Sprung.</summary>
    internal static byte[] Fragile() => Draw(340, 520, (canvas, paint) =>
    {
        using var cup = new SKPath();
        cup.MoveTo(70, 40);
        cup.LineTo(270, 40);
        cup.CubicTo(280, 190, 250, 260, 188, 276);
        cup.LineTo(188, 420);
        cup.LineTo(250, 456);
        cup.LineTo(250, 480);
        cup.LineTo(90, 480);
        cup.LineTo(90, 456);
        cup.LineTo(152, 420);
        cup.LineTo(152, 276);
        cup.CubicTo(90, 260, 60, 190, 70, 40);
        cup.Close();
        canvas.DrawPath(cup, paint);
        paint.Color = SKColors.White;
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = 11;
        using var crack = new SKPath();
        crack.MoveTo(196, 34);
        crack.LineTo(168, 96);
        crack.LineTo(204, 128);
        crack.LineTo(172, 196);
        canvas.DrawPath(crack, paint);
    });

    private const string Articles =
        """
        Artikel;Bezeichnung;Einheit;Lagerplatz
        FM-10042;Kugellager 12 mm;Stück;B-07-03
        FM-10043;Kugellager 15 mm;Stück;B-07-04
        FM-10110;Distanzhülse Messing;Satz;B-08-01
        FM-10275;Zahnriemen 6 mm;Meter;C-02-11
        FM-10310;Linsenfassung M42;Stück;A-01-05
        FM-10388;Federscheibe Edelstahl;Satz;B-08-02
        """;
}
