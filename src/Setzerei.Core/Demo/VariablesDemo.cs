// SPDX-License-Identifier: MIT
using Plakette.Core.Data;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using DatabaseKind = Plakette.Core.Data.DatabaseKind;

namespace Setzerei.Core.Demo;

/// <summary>Globale Variablen und Zähler mit Verlauf, Datenverbindungen und Ersetzungen eines erfundenen Werks.</summary>
public sealed class VariablesDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 400;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var admin = await context.AsAsync(DemoAccounts.Administrator, ct);
        await VariablesAsync(context, admin, ct);
        await ConnectionsAsync(context, admin, ct);
        await ReplacementsAsync(context.Get<ReplacementService>(), admin, ct);
    }

    private static async Task VariablesAsync(DemoContext context, IAccess admin, CancellationToken ct)
    {
        var variables = context.Get<GlobalVariableService>();
        await variables.CreateAsync(admin, new VariableInput { Name = "Charge", Description = "Laufende Charge der Montage", Kind = GlobalVariableKind.Value, Value = "2026-K18" }, ct);
        var batch = await variables.GetAsync(admin, "Charge", ct);
        await variables.SetValueAsync(admin, batch.Id, new VariableValue("2026-K19"), ct);
        await variables.CreateAsync(admin, new VariableInput { Name = "Schicht", Description = "Kennbuchstabe der Schicht", Kind = GlobalVariableKind.Value, Value = "F", Allowed = AllowedCharacters.Letters, Length = 1 }, ct);
        await variables.CreateAsync(admin, new VariableInput
        {
            Name = "Seriennummer", Description = "Fortlaufende Nummer der Typenschilder", Kind = GlobalVariableKind.Counter, Value = "104180", Prefix = "SN-", Minimum = "1", Maximum = "999999",
            Padding = PaddingMode.Left, PadCharacter = "0", FixedLength = true, Length = 6,
        }, ct);
        await variables.CreateAsync(admin, new VariableInput
        {
            Name = "Versandnummer", Description = "Packstücknummer, beginnt jeden Tag bei 1", Kind = GlobalVariableKind.Counter, Value = "1", Minimum = "1", Maximum = "9999", Padding = PaddingMode.Left, PadCharacter = "0",
            FixedLength = true, Length = 4, ResetValue = "1", DateReset = new DateResetInput { Kind = CounterResetKind.Date },
        }, ct);
        await variables.CreateAsync(admin, new VariableInput
        {
            Name = "Prüfplakette", Description = "Restbestand der vorbedruckten Rolle", Kind = GlobalVariableKind.Counter, Value = "4960", Minimum = "1", Maximum = "5000", Prefix = "P",
        }, ct);
        await variables.CreateAsync(admin, new VariableInput
        {
            Name = "Behälter", Description = "Kennung der Mehrwegbehälter, zwei Etiketten je Behälter", Kind = GlobalVariableKind.Counter, Value = "A9F0", Mode = CounterMode.Smart, RepeatEach = 2,
        }, ct);

        // Gezogen wie von Druckaufträgen, damit Stände und Verlauf glaubwürdig sind.
        var warehouse = await context.AsAsync(DemoAccounts.Operator, ct);
        var db = context.Get<Db>();
        var zone = TimeZoneInfo.FindSystemTimeZoneById((await context.Get<ISettings>().GetAsync<GeneralSettings>(ct)).TimeZone);
        var time = TimeZoneInfo.ConvertTime(context.Get<Clock>().Now, zone);
        foreach (var (names, labels) in new (string[] Names, int Labels)[] { (["Seriennummer"], 24), (["Versandnummer"], 6), (["Seriennummer"], 60), (["Behälter"], 7), (["Prüfplakette"], 38), (["Versandnummer"], 11), (["Seriennummer"], 12) })
            await db.WriteAsync(tx => variables.ReserveAsync(tx, warehouse.Actor, names, before => GlobalCounters.Advance(before, labels, time)), ct);
    }

    private static async Task ConnectionsAsync(DemoContext context, IAccess admin, CancellationToken ct)
    {
        var connections = context.Get<ConnectionService>();
        await connections.CreateAsync(admin, new ConnectionInput
        {
            Name = "Auftragsabwicklung", Description = "Lieferungen und Packstücke", Kind = DatabaseKind.SqlServer, Targets = new Optional<IReadOnlyList<ConnectionTargetInput>>(
            [
                new() { Environment = TargetEnvironment.Default, Server = "erp-db.werk-sued.example", Database = "Auftraege", Authentication = ConnectionLogin.Password, UserName = "etiketten_lesen", Password = "demo-kennwort" },
                new() { Environment = TargetEnvironment.Test, Server = "erp-test.werk-sued.example", Database = "Auftraege_Test", Authentication = ConnectionLogin.Password, UserName = "etiketten_lesen", Password = "demo-kennwort" },
            ], true),
        }, ct);
        await connections.CreateAsync(admin, new ConnectionInput
        {
            Name = "Prüfstand", Description = "Messwerte der Endprüfung", Kind = DatabaseKind.PostgreSql, TimeoutSeconds = 10, Targets = new Optional<IReadOnlyList<ConnectionTargetInput>>(
                [new() { Environment = TargetEnvironment.Default, Server = "messwerte.werk-sued.example", Database = "pruefung", Authentication = ConnectionLogin.Password, UserName = "setzerei", Password = "demo-kennwort" }], true),
        }, ct);
        if (await ArticlesAsync(context, admin, ct) is not { } articles) return;
        await connections.CreateAsync(admin, new ConnectionInput
        {
            Name = "Artikel", Description = "Artikelliste aus der Ablage", Kind = DatabaseKind.Csv, TextFile = new TextFileOptions { Delimiter = ";" },
            Targets = new Optional<IReadOnlyList<ConnectionTargetInput>>([new() { Environment = TargetEnvironment.Default, File = articles }], true),
        }, ct);
    }

    /// <summary>Artikelliste der Beispielablage oder <c>null</c>, wenn es sie nicht gibt.</summary>
    private static async Task<string?> ArticlesAsync(DemoContext context, IAccess admin, CancellationToken ct)
    {
        const string path = "Daten/Artikel.csv";
        if (context.Services.GetService(typeof(ILibrary)) is not ILibrary library) return null;
        try
        {
            return (await library.FindAsync(admin, path, ct)).Id;
        }
        catch (ApiException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private static async Task ReplacementsAsync(ReplacementService replacements, IAccess admin, CancellationToken ct)
    {
        await replacements.CreateAsync(admin, new ReplacementInput
        {
            Name = "Drucker", Description = "Druckerkürzel der Auftragsabwicklung", Purpose = ReplacementPurpose.Values, Match = ReplacementMatch.Whole, IgnoreCase = true,
            Entries = new Optional<IReadOnlyList<ReplacementEntryInput>>(
            [
                new() { Label = "Versand Tor 1", Search = "LP01", Replacement = "Versand 1" },
                new() { Label = "Versand Tor 2", Search = "LP02", Replacement = "Versand 2" },
                new() { Label = "Wareneingang", Search = "WE-LABEL", Replacement = "Wareneingang" },
                new() { Label = "Typenschilder", Search = "MONT3", Replacement = "Montage" },
            ], true),
        }, ct);
        await replacements.CreateAsync(admin, new ReplacementInput
        {
            Name = "Einheiten", Description = "Einheiten ausgeschrieben für das Lageretikett", Purpose = ReplacementPurpose.Values, Match = ReplacementMatch.Whole, IgnoreCase = false,
            Entries = new Optional<IReadOnlyList<ReplacementEntryInput>>(
                [new() { Search = "ST", Replacement = "Stück" }, new() { Search = "SA", Replacement = "Satz" }, new() { Search = "MTR", Replacement = "Meter" }, new() { Search = "KG", Replacement = "Kilogramm" }], true),
        }, ct);
        await replacements.CreateAsync(admin, new ReplacementInput
        {
            Name = "Zugang Messwerte", Description = "Wechselndes Kennwort des Prüfstands", Purpose = ReplacementPurpose.Connections, Match = ReplacementMatch.Part,
            Entries = new Optional<IReadOnlyList<ReplacementEntryInput>>([new() { Label = "Kennwort Prüfstand", Search = "%PRUEFSTAND%", Replacement = "demo-kennwort" }], true),
        }, ct);
    }
}
