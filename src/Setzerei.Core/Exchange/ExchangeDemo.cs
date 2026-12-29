// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Plakette.Core.Settings;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using static Setzerei.Core.Demo.LibraryDemo;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Beispiele für Abgleich und Übernahme: ein Zugang für einen anderen Server, ein simulierter Testserver mit einem erledigten Lauf und einer
/// Vorschau, in der etwas zu entscheiden und zuzuordnen ist und eine Freigabe zurückgenommen wurde, eine erledigte Übernahme und eine, der noch ein Bild fehlt.
/// </summary>
public sealed class ExchangeDemo : IDemoSeeder
{
    private const string Shop = "Pakete von heute";

    private static readonly string Maintenance = Ids.New(), Pipes = Ids.New(), Schedule = Ids.New(), Grease = Ids.New(), Defect = Ids.New(), Pipe = Ids.New(), Notice = Ids.New(), Oil = Ids.New();

    /// <inheritdoc/>
    public int Order => 700;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var admin = await context.AsAsync(DemoAccounts.Administrator, ct);
        var partner = await PartnerAsync(context, admin, ct);
        await SyncAsync(context, admin, partner, ct);
        await ImportsAsync(context, admin, ct);
    }

    /// <summary>Das Werk Nord holt von hier.</summary>
    private static async Task<PartnerRow> PartnerAsync(DemoContext context, IAccess admin, CancellationToken ct)
    {
        var partners = context.Get<PartnerService>();
        var tree = await context.Get<FolderService>().TreeAsync(admin, ct);
        var created = await partners.CreateAsync(admin, new PartnerInput
        {
            Name = "Werk Nord", FolderIds = new Optional<IReadOnlyList<string>?>([.. tree.Items.Where(f => f.Path is "Versand" or "Bilder").Select(f => f.Id)], true), Parts = new ExchangeParts { WebApps = true },
        }, ct);
        return await partners.AuthenticateAsync(created.Key, "192.0.2.40", "Werk Nord", ct);
    }

    private static async Task SyncAsync(DemoContext context, IAccess admin, PartnerRow partner, CancellationToken ct)
    {
        var source = new DemoSource();
        context.Keep(source);
        var now = context.Get<Clock>().Now;
        var folders = context.Get<FolderService>();
        var target = await folders.CreateAsync(admin, new FolderInput { Name = "Technik", Description = "Vorlagen der Instandhaltung, geprüft auf dem Testserver" }, ct);
        await context.Get<FileService>().UploadAsync(admin, new UploadInput
        {
            Path = "Technik/Rohrleitungen", Name = "Rohrkennzeichnung.plakette", Content = PipeLabel(false), Comment = "Schnell selbst gemacht, bis die geprüfte kommt", Conflict = UploadConflict.Revision,
        }, ct);

        source.Manifest = Manifest(source, now.AddDays(-3), later: false, []);
        var sources = context.Get<SourceService>();
        var item = await sources.CreateAsync(admin, new SourceInput
        {
            Name = "Testserver Technik", Url = source.Url, Key = source.Key,
            Definition = new SyncDefinition { TargetFolderId = target.Id, Parts = new ExchangeParts { WebApps = true }, Schedule = new SyncSchedule { Times = ["05:30"], Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday] } },
        }, ct);

        var runs = context.Get<SyncService>();
        var first = await runs.PreviewAsync(admin, item.Id, ct);
        await WorkAsync(context, item.Id, first.Id, ct);
        await runs.StartAsync(admin, first.Id, ct);
        await WorkAsync(context, item.Id, first.Id, ct);
        await context.Get<Db>().WriteAsync(tx => tx.ExecuteAsync(
            "UPDATE exchange_runs SET created_at = created_at - @ago, planned_at = planned_at - @ago, started_at = started_at - @ago, finished_at = finished_at - @ago WHERE id = @Id",
            new { first.Id, ago = (long)TimeSpan.FromDays(3).TotalMilliseconds }), ct);

        source.Manifest = Manifest(source, now, later: true, await AppAsync(context, partner, ct));
        await WorkAsync(context, item.Id, (await runs.PreviewAsync(admin, item.Id, ct)).Id, ct);
    }

    private static Task WorkAsync(DemoContext context, string sourceId, string runId, CancellationToken ct) => WorkAsync(context, SyncRunner.LeaseOf(sourceId),
        lease => context.Get<SyncRunner>().RunAsync(runId, lease, ct), "SELECT COUNT(*) FROM exchange_runs WHERE id = @id AND state IN ('planning', 'running')", runId, ct);

    /// <summary>Erledigt etwas gleich hier: Beim Anlegen der Beispiele läuft der Arbeiter des Servers noch nicht. Läuft er doch, wartet es auf ihn.</summary>
    private static async Task WorkAsync(DemoContext context, string leaseName, Func<ILease, Task> run, string open, string id, CancellationToken ct)
    {
        var db = context.Get<Db>();
        while (await db.ReadAsync(r => r.ScalarAsync<long>(open, new { id }), ct) > 0)
        {
            await using var lease = await context.Get<ILeases>().TryAcquireAsync(leaseName, ct);
            if (lease is not null) await run(lease);
            else await Task.Delay(50, ct);
        }
    }

    /// <summary>Eine Web-Anwendung, wie sie der Testserver hätte: Vorlage von dort, ein Drucker, den es hier nicht gibt.</summary>
    private static async Task<IReadOnlyList<FeedObject>> AppAsync(DemoContext context, PartnerRow partner, CancellationToken ct)
    {
        var app = (await context.Get<FeedService>().ManifestAsync(partner, ct)).Objects.FirstOrDefault(o => o.Kind == ExchangeKind.WebApp && o.Name == Shop);
        if (app is null) return [];
        var text = JsonSerializer.Serialize(app, SetzereiJson.Column).Replace(Shop, "Störungen melden", StringComparison.Ordinal);
        var uses = new List<FeedUse>();
        var printers = 0;
        foreach (var use in app.Uses)
        {
            var id = use.Kind == ExchangeReferenceKind.File ? Defect : Ids.New();
            text = text.Replace(use.Id, id, StringComparison.Ordinal);
            uses.Add(use with { Id = id, Name = use.Kind switch { ExchangeReferenceKind.File => "Instandhaltung/Störungsmeldung.plakette", ExchangeReferenceKind.Printer => $"Testdrucker Werkstatt {++printers}", _ => use.Name } });
        }
        return [(JsonSerializer.Deserialize<FeedObject>(text, SetzereiJson.Column) ?? app) with { Id = Ids.New(), Description = "Aushang für Anlagen, die gerade stehen", Uses = uses }];
    }

    private static FeedManifest Manifest(DemoSource source, DateTimeOffset at, bool later, IReadOnlyList<FeedObject> objects)
    {
        List<FeedFile> files =
        [
            File(Schedule, Maintenance, "Wartungsplakette.plakette", "Runde Plakette für die nächste Wartung", later ? "2.0" : "1.0", MaintenanceLabel(later), later ? "Prüfer mit auf das Etikett" : "Erste Fassung", later ? 1 : 20),
            File(Defect, Maintenance, "Störungsmeldung.plakette", "Rot umrandet, zum Aufhängen an der Anlage", "1.2", DefectLabel(), "Telefonnummer der Werkstatt", 12),
        ];
        if (later) files.Add(File(Pipe, Pipes, "Rohrkennzeichnung.plakette", "Medium und Fließrichtung", "1.0", PipeLabel(true), "Abgestimmt mit der Arbeitssicherheit", 2));
        else
        {
            files.Add(File(Grease, Maintenance, "Schmierstoff.plakette", null, "1.0", GreaseLabel(), null, 30));
            files.Add(File(Oil, Maintenance, "Getriebeöl.plakette", null, "1.0", OilLabel(), null, 45));
        }
        if (later) files.Add(File(Notice, Maintenance, "Aushang.plakette", null, "1.0", NoticeLabel(), "Neu für die Werkstatt", 1));
        return new FeedManifest
        {
            At = at, Files = files, Objects = objects,
            Withdrawn = later ? [new FeedWithdrawal { Id = Grease, By = "Dr. Ines Vogt", At = at.AddHours(-20), Reason = "Sorte ist nicht mehr zugelassen, neue Vorlage folgt" }] : [],
            Folders = [new FeedFolder { Id = Maintenance, Name = "Instandhaltung", Description = "Wartung und Störungen" }, .. later ? [new FeedFolder { Id = Pipes, Name = "Rohrleitungen" }] : Array.Empty<FeedFolder>()],
            Source = new FeedHello
            {
                Format = FeedService.Format, Instance = SourceId, Name = "Testserver Technik", Environment = new ServerEnvironment(EnvironmentKind.Test, null, null), Version = ProductInfo.Version, Partner = "Werk Süd",
                Parts = new ExchangeParts { WebApps = true },
            },
        };

        FeedFile File(string id, string folder, string name, string? description, string number, byte[] content, string? comment, int days) => new()
        {
            Id = id, FolderId = folder, Name = name, Kind = LibraryFileKind.Template, Description = description, Tags = ["Technik"],
            Revision = new FeedRevision
            {
                Id = Ids.New(), Number = number, Sha256 = source.Put(content), Size = content.Length, Comment = comment, Author = "Paul Reimers", AuthoredAt = at.AddDays(-days - 1), Publisher = "Dr. Ines Vogt", PublishedAt = at.AddDays(-days),
                Approvals =
                [
                    new OriginApproval { At = at.AddDays(-days - 1), By = "Paul Reimers", Workflow = new HistoryName("Technische Prüfung", null), Step = new HistoryName("In Prüfung", null), Status = ApprovalStatus.Locked },
                    new OriginApproval { At = at.AddDays(-days), By = "Dr. Ines Vogt", Workflow = new HistoryName("Technische Prüfung", null), Step = new HistoryName("Freigegeben", null), Status = ApprovalStatus.Published, Signed = true },
                ],
            },
        };
    }

    private static readonly string SourceId = Ids.New();

    // ----- Übernahme -----

    private static async Task ImportsAsync(DemoContext context, IAccess admin, CancellationToken ct)
    {
        var tree = await context.Get<FolderService>().TreeAsync(admin, ct);
        var archive = tree.Items.Single(f => f.Path == "Archiv 2024").Id;
        var done = await StockAsync(context, admin, "Rechner am Packplatz 2", archive, ct,
            ("Packplatz/Karton.plakette", Label("Karton", 100, 50, [Ask("Inhalt", "Inhalt", "Kleinteile")], Text(6, 6, "Inhalt", 3), Text(6, 14, "{Inhalt}", 8, true))),
            ("Packplatz/Leergut.plakette", Label("Leergut", 60, 40, [], Text(5, 12, "Leergut", 11, true))));
        await context.Get<ImportService>().StartAsync(admin, done.Id, done.Version, ct);
        await WorkAsync(context, done.Id, ct);

        await StockAsync(context, admin, "Werkstatt, alter Rechner", null, ct,
            ("Werkstatt/Etiketten/Prüfmittel.plakette", Label("Prüfmittel", 60, 30, [Ask("Nummer", "Prüfmittelnummer", "PM-0417")], Picture(3, 3, 14, 14, @"C:\Etiketten\Bilder\Werkstatt.png"), Text(20, 5, "Prüfmittel", 3), Text(20, 11, "{Nummer}", 6, true))),
            ("Werkstatt/Etiketten/Werkzeugausgabe.plakette", Label("Werkzeug", 60, 40, [Ask("Name", "Ausgegeben an", "Jonas Kern")], Picture(3, 3, 12, 12, @"C:\Etiketten\Bilder\Schluessel.png"), Text(18, 5, "Ausgegeben an", 3), Text(18, 11, "{Name}", 5, true))),
            ("Werkstatt/Bilder/Werkstatt.png", Fragile()),
            ("Werkstatt/Etiketten/Mailvorlage.msg", [1, 2, 3, 4]),
            ("Werkstatt/einstellungen.json", Settings(context)),
            ("Werkstatt/global-variables.json", VariableFile.Write([new GlobalVariable { Name = "Werkstattleitung", Value = "Jonas Kern" }])));
    }

    private static async Task<ImportItem> StockAsync(DemoContext context, IAccess admin, string name, string? target, CancellationToken ct, params (string Path, byte[] Content)[] files)
    {
        var imports = context.Get<ImportService>();
        var item = await imports.CreateAsync(admin, new ImportCreate { Name = name, Options = new StockOptions { TargetFolderId = target } }, ct);
        foreach (var (path, content) in files) await imports.UploadAsync(admin, item.Id, path, new MemoryStream(content), ct);
        await imports.CheckAsync(admin, item.Id, ct);
        await WorkAsync(context, item.Id, ct);
        return await imports.GetAsync(admin, item.Id, ct);
    }

    private static Task WorkAsync(DemoContext context, string importId, CancellationToken ct) => WorkAsync(context, ImportRunner.LeaseOf(importId),
        lease => context.Get<ImportRunner>().RunAsync(importId, lease, ct), "SELECT COUNT(*) FROM exchange_imports WHERE id = @id AND state IN ('checking', 'running')", importId, ct);

    /// <summary>Einstellungsdatei von Plakette mit zwei Druckern; die Adressen stehen für kein Gerät (RFC 5737).</summary>
    private static byte[] Settings(DemoContext context)
    {
        var file = Path.Combine(context.Get<DataFolder>().Temp, Ids.New() + ".json");
        try
        {
            SettingsStore.Save(new PlaketteSettings
            {
                Printers = [new PrinterDefinition("werkstatt", "Werkstatt", PrinterKind.Network, "192.0.2.61:9100", 203), new PrinterDefinition("waage", "Waage Kleinteile", PrinterKind.Serial, "COM3")],
            }, file);
            return File.ReadAllBytes(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // ----- Etiketten -----

    private static byte[] MaintenanceLabel(bool inspector)
    {
        List<Variable> variables = [Ask("Anlage", "Anlage", "Presse 3", true), Ask("Termin", "Nächste Wartung", "06/2027", true)];
        List<LabelItem> items = [Box(1, 1, 58, 38, 0.8), Text(5, 4, "Nächste Wartung", 3.2), Text(5, 10, "{Termin}", 10, true), Text(5, 25, "{Anlage}", 4.5, true)];
        if (inspector)
        {
            variables.Add(Ask("Prüfer", "Geprüft von", "J. Kern"));
            items.Add(Text(5, 32, "Geprüft: {Prüfer}", 3));
        }
        return Label("Wartung", 60, 40, [.. variables], [.. items]);
    }

    private static byte[] DefectLabel() => Label("Störung", 100, 70, [Ask("Anlage", "Anlage", "Bandsäge 1", true), Ask("Grund", "Was ist defekt?", "Not-Aus klemmt")],
        Box(2, 2, 96, 66, 2), Text(8, 8, "Außer Betrieb", 10, true), Text(8, 24, "{Anlage}", 7, true), Text(8, 36, "{Grund}", 5), Text(8, 56, "Werkstatt: Telefon 417", 4));

    private static byte[] GreaseLabel() => Label("Schmierstoff", 50, 30, [Ask("Sorte", "Sorte", "KP2K-30", true)], Text(4, 4, "Schmierstoff", 3), Text(4, 11, "{Sorte}", 8, true));

    private static byte[] OilLabel() => Label("Getriebeöl", 50, 30, [Ask("Datum", "Nächster Wechsel", "03/2027", true)], Text(4, 4, "Nächster Ölwechsel", 3), Text(4, 11, "{Datum}", 8, true));

    private static byte[] NoticeLabel() => Label("Aushang", 100, 60, [Ask("Text", "Text", "Heute Wartung von 10 bis 12 Uhr", true)], Text(6, 6, "Werkstatt", 4), Line(0, 14, 100, 0.8), Text(6, 24, "{Text}", 6, true));

    private static byte[] PipeLabel(bool approved) => approved
        ? Label("Rohr", 120, 30, [Ask("Medium", "Medium", "Kühlwasser Vorlauf", true), Ask("Temperatur", "Temperatur", "12 °C")], Box(1, 1, 118, 28, 1), Text(6, 5, "{Medium}", 8, true), Text(6, 18, "{Temperatur}", 5), Text(92, 9, ">>>", 10, true))
        : Label("Rohr", 100, 25, [Ask("Medium", "Medium", "Kühlwasser", true)], Text(5, 7, "{Medium}", 9, true));
}
