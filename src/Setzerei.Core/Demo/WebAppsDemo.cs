// SPDX-License-Identifier: MIT
using System.Text;
using Plakette.Core.Data;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using Setzerei.Core.WebApps;
using DatabaseKind = Plakette.Core.Data.DatabaseKind;

namespace Setzerei.Core.Demo;

/// <summary>Web-Anwendungen eines erfundenen Werks: mit Versandliste, Nachschlagen, fester Auswahl und ganzem Ordner, dazu zwei Arbeitsplätze und ein Ausweis.</summary>
public sealed class WebAppsDemo : IDemoSeeder
{
    /// <summary>Inhalt des Beispielausweises von <see cref="DemoAccounts.Operator"/> für die Anmeldung am Arbeitsplatz.</summary>
    public const string Badge = "LENA-2231";

    private const string Deliveries =
        """
        Lieferung;Empfänger;Straße;Ort;Sendung;Gewicht;Pakete;Status
        L-48207;Hansen Modellbau;Fischmarkt 21;22767 Hamburg;340212341104826078;2,2;1;versendet
        L-48209;Lichtwerk Jena GmbH;Carlstraße 33;07743 Jena;340212341104826092;6,0;2;versendet
        L-48211;Weidner Optik GmbH;Lindenstraße 14;70173 Stuttgart;340212341104826115;7,4;2;offen
        L-48212;Alpenwerk Präzision AG;Industriering 8;87435 Kempten;340212341104826122;12,0;3;offen
        L-48213;Hansen Modellbau;Fischmarkt 21;22767 Hamburg;340212341104826139;1,8;1;offen
        L-48214;Rheintal Pumpen KG;Am Hafen 5;77694 Kehl;340212341104826146;22,5;4;offen
        L-48215;Lichtwerk Jena GmbH;Carlstraße 33;07743 Jena;340212341104826153;3,1;1;offen
        L-48216;Bäckerei Ostermann;Marktplatz 2;49074 Osnabrück;340212341104826160;0,9;1;offen
        L-48217;Fahrradhaus Kleve;Tiergartenstraße 60;47533 Kleve;340212341104826177;5,6;2;offen
        L-48218;Weidner Optik GmbH;Lindenstraße 14;70173 Stuttgart;340212341104826184;4,2;1;offen
        """;

    /// <inheritdoc/>
    public int Order => 500;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var admin = await context.AsAsync(DemoAccounts.Administrator, ct);
        var apps = context.Get<WebAppService>();
        var library = context.Get<ILibrary>();
        var directory = context.Get<IPrinterDirectory>();
        var folders = (await context.Get<FolderService>().TreeAsync(admin, ct)).Items.ToDictionary(f => f.Path, f => f.Id, StringComparer.Ordinal);
        var articles = await ConnectionAsync("Artikel");
        var deliveries = await DeliveriesAsync(context, admin, ct);
        var (gate1, gate2, gate3) = (await PrinterAsync("Versand Tor 1"), await PrinterAsync("Versand Tor 2"), await PrinterAsync("Versand Tor 3"));
        var (line1, line2, line3) = (await PrinterAsync("Linie 1 Typenschild"), await PrinterAsync("Linie 2 Typenschild"), await PrinterAsync("Linie 3 Karton"));
        var receiving = await PrinterAsync("Wareneingang");
        var lena = Member(WebAppMemberKind.User, context.UserIds[DemoAccounts.Operator]);
        var shippingTeam = Member(WebAppMemberKind.Group, context.GroupIds["Versand"]);
        var qualityTeam = Member(WebAppMemberKind.Group, context.GroupIds["Qualität"]);

        var shipping = await PublishedAsync("Pakete von heute", "Lieferungen anhaken, Etiketten drucken", new()
        {
            Sources = [await FileAsync("Versand/Versandetikett.plakette")],
            Printers = new() { Mode = WebAppPrinterMode.Station, PrinterIds = [gate1, gate2, gate3], DefaultId = gate1 },
            Fields = [new() { Name = "Packstück", Mode = WebAppFieldMode.Hidden }],
            Records = new()
            {
                ConnectionId = deliveries, KeyColumn = "Lieferung", Columns = ["Lieferung", "Empfänger", "Ort", "Gewicht"], QuantityColumn = "Pakete",
                Fields = [.. new[] { "Empfänger", "Straße", "Ort", "Sendung", "Gewicht" }.Select(c => new WebAppColumn(c, c))],
                Filters = [new("Status", Value: "offen")], // Versendetes bekommt kein zweites Etikett
            },
            Options = new() { MaxLabels = 100, Reprint = true },
        }, shippingTeam);

        await PublishedAsync("Artikeletiketten", "Artikel scannen oder suchen, der Rest füllt sich von selbst", new()
        {
            Sources = [await FileAsync("Lager/Artikeletikett.plakette")],
            Printers = new() { PrinterIds = [receiving, line3], DefaultId = receiving },
            Fields =
            [
                new()
                {
                    Name = "Artikel", Label = "Artikelnummer", Help = "Steht auf dem Regaletikett. Scannen geht auch.", Required = true,
                    Lookup = new() { ConnectionId = articles, Column = "Artikel", LabelColumn = "Bezeichnung", Fill = [new("Bezeichnung", "Bezeichnung"), new("Einheit", "Einheit")] },
                },
                new() { Name = "Bezeichnung" },
                new() { Name = "Einheit" },
            ],
            Options = new() { Quantity = 1, MaxLabels = 200, Reprint = true, PrintCode = "DRUCKEN" },
        }, lena, qualityTeam, Member(WebAppMemberKind.User, context.UserIds[DemoAccounts.Administrator]));

        var plates = await PublishedAsync("Typenschilder Montage", "Silberne Folie, ein Schild je Gerät", new()
        {
            Sources = [await FileAsync("Produktion/Typenschild.plakette")],
            Printers = new() { PrinterIds = [line1, line2], DefaultId = line1 },
            Fields = [new() { Name = "Typ", Choices = ["NF-120 S", "NF-220 S", "NF-220 M", "NF-380 M"], Required = true }, new() { Name = "Baujahr", Mode = WebAppFieldMode.ReadOnly, Value = "2026" }],
            Options = new() { MaxLabels = 50, AfterPrint = WebAppAfterPrint.Keep, Reprint = true },
        }, lena with { PrinterIds = [line2] }, qualityTeam);
        await apps.UpdateAsync(admin, plates.Id, new WebAppInput
        {
            Draft = plates.Draft with { Fields = [plates.Draft.Fields[0] with { Help = "Steht auf dem Auftragszettel oben rechts" }, plates.Draft.Fields[1]] },
        }, plates.Version, ct);

        await PublishedAsync("Lager und Regale", "Alle Etiketten des Lagers", new()
        {
            Sources = [new WebAppSource(WebAppSourceKind.Folder, folders["Lager"])],
            Printers = new() { Mode = WebAppPrinterMode.Own },
            Options = new() { AfterPrint = WebAppAfterPrint.Choose, AskCopies = true },
        }, shippingTeam with { Values = [new WebAppMemberValue("Halle", "2", true)] });

        await CreateAsync("Rückläufer", "Aufkleber für Rücksendungen", new()
        {
            Sources = [await FileAsync("Versand/Adressaufkleber.plakette")],
            Printers = new() { PrinterIds = [gate2] },
            Fields = [new() { Name = "Name", Label = "Absender", Required = true }, new() { Name = "Straße" }, new() { Name = "Ort", Label = "Postleitzahl und Ort" }],
        });

        var inventory = await PublishedAsync("Inventur 2025", "Regaletiketten für die Jahresinventur", new()
        {
            Sources = [await FileAsync("Lager/Lagerplatz.plakette")], Printers = new() { PrinterIds = [receiving] }, Options = new() { RecordValues = false },
        }, shippingTeam);
        await apps.SetEnabledAsync(admin, inventory.Id, false, inventory.Version, ct);

        await StationsAsync(context, admin, (gate1, gate2, line1), [shipping.Id], ct);

        async Task<WebAppSource> FileAsync(string path) => new(WebAppSourceKind.File, (await library.FindAsync(admin, path, ct)).Id);

        async Task<string> PrinterAsync(string name) => (await directory.FindAsync(admin, name, PrinterRight.Print, ct)).Id;

        async Task<string> ConnectionAsync(string name) => (await context.Get<ConnectionService>().ListAsync(admin, new ListQuery { Text = name }, ct)).Items.First(c => c.Name == name).Id;

        Task<WebAppDetail> CreateAsync(string name, string description, WebAppDefinition draft) =>
            apps.CreateAsync(admin, new WebAppInput { Name = name, Description = description, Draft = draft }, ct);

        async Task<WebAppDetail> PublishedAsync(string name, string description, WebAppDefinition draft, params WebAppMember[] members)
        {
            var app = await CreateAsync(name, description, draft);
            app = await apps.SetMembersAsync(admin, app.Id, new WebAppMembersInput { Members = members }, app.Version, ct);
            return await apps.PublishAsync(admin, app.Id, app.Version, ct);
        }
    }

    private static WebAppMember Member(WebAppMemberKind kind, string id) => new() { Kind = kind, Id = id };

    /// <summary>Versandliste in der Ablage samt Datenverbindung.</summary>
    private static async Task<string> DeliveriesAsync(DemoContext context, IAccess admin, CancellationToken ct)
    {
        var file = await context.Get<FileService>().UploadAsync(admin, new UploadInput { Path = "Daten", Name = "Versandliste.csv", Content = Encoding.UTF8.GetBytes(Deliveries), Comment = "Lieferungen von heute" }, ct);
        return (await context.Get<ConnectionService>().CreateAsync(admin, new ConnectionInput
        {
            Name = "Versandliste", Description = "Lieferungen von heute aus der Auftragsabwicklung", Kind = DatabaseKind.Csv, TextFile = new TextFileOptions { Delimiter = ";" },
            Targets = new Optional<IReadOnlyList<ConnectionTargetInput>>([new() { Environment = TargetEnvironment.Default, File = file.File.Id }], true),
        }, ct)).Id;
    }

    /// <summary>Ein Arbeitsplatz wartet auf sein Gerät, der andere läuft schon; Lena hat einen Ausweis.</summary>
    private static async Task StationsAsync(DemoContext context, IAccess admin, (string Gate1, string Gate2, string Line) printers, string[] shippingApps, CancellationToken ct)
    {
        var stations = context.Get<StationService>();
        await stations.CreateAsync(admin, new WebAppStationInput
        {
            Name = "Warenausgang Tor 1", Description = "Tablet am Packtisch", PrinterIds = new Optional<IReadOnlyList<string>>([printers.Gate1, printers.Gate2], true),
            AppIds = new Optional<IReadOnlyList<string>?>(shippingApps, true), IdleSeconds = 90,
        }, ct);
        var line = await stations.CreateAsync(admin, new WebAppStationInput
        {
            Name = "Montage Linie 1", Description = "Rechner neben dem Prüfstand", PrinterIds = new Optional<IReadOnlyList<string>>([printers.Line], true), IdleSeconds = 180, ManagementSignIn = false,
        }, ct);
        var pairing = await stations.StartPairingAsync(admin, line.Id, ct);
        await stations.PairAsync(pairing.Code, new ClientInfo("192.0.2.31", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36"), ct);
        await context.Get<WebAppCodes>().AddBadgeAsync(admin, context.UserIds[DemoAccounts.Operator], Badge, "Werksausweis", ct);
        await context.Get<Db>().WriteAsync(tx => context.Get<ISettings>().UpdateAsync<StationSettings>(tx, context.System.Actor, s => s with { Title = "Nordhafen Feinmechanik", Notice = "Fragen? Schichtleitung, Telefon 214" }), ct);
    }
}
