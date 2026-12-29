// SPDX-License-Identifier: MIT
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Demo;

/// <summary>Drei Druckergruppen mit simulierten Druckern in verschiedenen Zuständen, Druckprofile und drei Geräte, die nur die Suche findet.</summary>
public sealed class PrintersDemo : IDemoSeeder
{
    private static readonly PrinterMedia Shipping = new() { Name = "Versandrolle 100 × 150", WidthMm = 100, LengthMm = 150, Media = MediaType.Gap, Method = PrintMethod.DirectThermal };
    private static readonly PrinterMedia TypePlate = new() { Name = "Polyester silber 70 × 40", WidthMm = 70, LengthMm = 40, Media = MediaType.Gap, Method = PrintMethod.ThermalTransfer };
    private static readonly PrinterMedia Goods = new() { Name = "Warenetikett 80 × 50", WidthMm = 80, LengthMm = 50, Media = MediaType.Gap, Method = PrintMethod.DirectThermal };

    /// <inheritdoc/>
    public int Order => 300;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var profiles = context.Get<PrintProfileService>();
        var paper = await profiles.CreateAsync(context.System, new PrintProfileInput
        {
            Name = "Thermopapier Versand", Description = "Schnell und kräftig, für Papieretiketten ohne Farbband", Settings = new PrintSettings { Darkness = 18, SpeedIps = 6, PrintMode = PrintMode.TearOff },
        }, ct);
        var polyester = await profiles.CreateAsync(context.System, new PrintProfileInput
        {
            Name = "Polyester mit Harzband", Description = "Typenschilder: langsam drucken, dann bleibt die Schrift wischfest", Settings = new PrintSettings { Darkness = 24, SpeedIps = 3, PrintMode = PrintMode.PeelOff, Media = MediaType.Gap },
        }, ct);

        var dispatch = await GroupAsync("Versand", "Halle 1, Tore 1 bis 3");
        var production = await GroupAsync("Produktion", "Halle 2, Linien und Prüfplatz");
        var warehouse = await GroupAsync("Lager", "Wareneingang, Hochregal und Kühlhaus");

        var gate1 = await AddAsync(dispatch, "Versand Tor 1", "Halle 1, Tor 1", ["Versand", "Gefahrgut"], x => x with { Model = "Thermo 4", LoadedMedia = Shipping, SettingsSource = PrinterSettingsSource.Profile, PrintProfileId = paper.Id });
        var gate2 = await AddAsync(dispatch, "Versand Tor 2", "Halle 1, Tor 2", ["Versand"], x => x with { Model = "Thermo 4", LoadedMedia = Shipping, SettingsSource = PrinterSettingsSource.Profile, PrintProfileId = paper.Id });
        await AddAsync(dispatch, "Versand Tor 3", "Halle 1, Tor 3", ["Versand"], x => x with { Model = "Thermo 4", LoadedMedia = Shipping, SettingsSource = PrinterSettingsSource.Profile, PrintProfileId = paper.Id }, s => s.HeadOpen = true);
        await context.Get<PrinterService>().CreateAsync(context.System, new PrinterInput
        {
            Name = "Versand gesamt", Description = "Verteilt große Mengen auf die Tore 1 und 2", Location = "Halle 1", GroupId = dispatch, Connection = PrinterConnection.Group,
            GroupMode = PrinterGroupMode.RoundRobin, MemberIds = List(gate1, gate2), Tags = List("Versand"),
        }, ct);

        await AddAsync(production, "Linie 1 Typenschild", "Halle 2, Linie 1", ["Typenschild"], x => x with { Model = "Industrie 6", Dpi = 300, LoadedMedia = TypePlate, SettingsSource = PrinterSettingsSource.Profile, PrintProfileId = polyester.Id });
        await AddAsync(production, "Linie 2 Typenschild", "Halle 2, Linie 2", ["Typenschild"], x => x with { Model = "Industrie 6", Dpi = 300, LoadedMedia = TypePlate, SettingsSource = PrinterSettingsSource.Profile, PrintProfileId = polyester.Id }, s => s.PaperOut = true);
        await AddAsync(production, "Linie 3 Karton", "Halle 2, Linie 3", ["Karton"], x => x with { Model = "Industrie 6", Settings = new PrintSettings { Darkness = 21, TopShiftMm = 1.5 }, SettingsSource = PrinterSettingsSource.Own }, s => s.MaterialLow = true);
        var testing = await AddAsync(production, "Prüfplatz", "Halle 2, Labor", ["Prüfung"], x => x with { Model = "Tisch 2", Dpi = 300 });
        await AddAsync(production, "Linie 4 Altgerät", "Halle 2, Linie 4", [], x => x with { Description = "Beantwortet keine Statusabfragen", Model = "Tisch 1" }, s => s.AnswersStatus = false);

        var receiving = await AddAsync(warehouse, "Wareneingang", "Halle 3, Rampe", ["Lager"], x => x with { Model = "Thermo 4", LoadedMedia = Goods });
        var highBay = await AddAsync(warehouse, "Hochregal", "Halle 3, Gang 7", ["Lager"], x => x with { Model = "Thermo 4", LoadedMedia = Shipping }, s => s.Mode = SimulatorMode.Refuse);
        await AddAsync(warehouse, "Kühlhaus", "Halle 4, Schleuse", ["Lager", "Kühlhaus"], x => x with { Model = "Tisch 2" }, s => s.Mode = SimulatorMode.Refuse);
        await AddAsync(warehouse, "Mobile Kommissionierung", "Halle 3", ["Lager"], x => x with { Description = "Ersatzgerät, wartet auf neuen Akku", Model = "Gürtel 3", Enabled = false });

        var printers = context.Get<PrinterService>();
        var anna = await context.AsAsync(DemoAccounts.Administrator, ct);
        await printers.ControlAsync(anna, testing, new PrinterControl { Action = PrinterControlAction.Hold, Reason = "Neue Rolle wird freigegeben" }, ct);
        await printers.ControlAsync(anna, highBay, new PrinterControl { Action = PrinterControlAction.Redirect, TargetId = receiving, Reason = "Gerät ist in Reparatur" }, ct);

        // Geräte, die noch nicht eingerichtet sind: Die Suche soll in der Demo etwas finden
        var unknown = new[] { "Büro", "Retouren", "Werkstatt" }.Select(context.AddPrinter).ToList();
        await context.Get<Db>().WriteAsync(tx => context.Get<ISettings>().UpdateAsync<PrinterDiscoverySettings>(tx, context.System.Actor, s => s with
        {
            Networks = ["127.0.0.1/32"], Ports = [.. unknown.Select(p => p.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))], UseSnmp = false,
        }), ct);

        async Task<string> GroupAsync(string name, string description) => (await context.Get<PrinterGroupService>().CreateAsync(context.System, new PrinterGroupInput { Name = name, Description = description }, ct)).Id;

        async Task<string> AddAsync(string group, string name, string location, string[] tags, Func<PrinterInput, PrinterInput> more, Action<PrinterSimulator>? state = null)
        {
            var simulator = context.AddPrinter(name);
            state?.Invoke(simulator);
            var printer = await context.Get<PrinterService>().CreateAsync(context.System, more(new PrinterInput
            {
                Name = name, Location = location, GroupId = group, Connection = PrinterConnection.Network, Address = simulator.Address, Language = PrinterLanguage.Zpl, Dpi = 203, Tags = List(tags),
            }), ct);
            return printer.Id;
        }
    }

    private static Optional<IReadOnlyList<string>> List(params string[] values) => new(values, true);
}
