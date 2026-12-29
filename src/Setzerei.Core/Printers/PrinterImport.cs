// SPDX-License-Identifier: MIT
using System.Globalization;
using Plakette.Core.Model;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Tabelle zum Einlesen.</summary>
public sealed record PrinterImportRequest
{
    /// <summary>Inhalt der CSV-Datei.</summary>
    public string? Text { get; init; }

    /// <summary>Statt <see cref="Text"/>: Inhalt einer Arbeitsmappe (XLSX); es gilt ihr erstes sichtbares Blatt.</summary>
    public byte[]? Workbook { get; init; }

    /// <summary>Gruppe für neue Drucker, deren Zeile keine nennt.</summary>
    public string? GroupId { get; init; }

    /// <summary>Drucker, die es schon gibt (gleicher Name), mit den Werten der Tabelle ändern statt sie abzulehnen.</summary>
    public bool UpdateExisting { get; init; }

    /// <summary>Beim Übernehmen: Nummern der gewünschten Zeilen; ohne Angabe alle fehlerfreien.</summary>
    public IReadOnlyList<int>? Lines { get; init; }
}

/// <summary>Was mit einer Zeile geschieht.</summary>
public enum PrinterImportAction
{
    /// <summary>Neuer Drucker.</summary>
    Create,

    /// <summary>Vorhandener Drucker wird geändert.</summary>
    Update,

    /// <summary>Fehler; die Zeile lässt sich nicht übernehmen.</summary>
    Error,
}

/// <summary>Geprüfte Zeile.</summary>
/// <param name="Line">Nummer in der Datei.</param>
/// <param name="Action">Was mit ihr geschieht.</param>
/// <param name="Values">Werte je Spalte, wie sie in der Datei stehen.</param>
/// <param name="Errors">Fehler je Spalte.</param>
public sealed record PrinterImportRow(int Line, PrinterImportAction Action, IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, IReadOnlyList<FieldError>> Errors);

/// <summary>Vorschau.</summary>
/// <param name="Columns">Erkannte Spalten in ihrer Reihenfolge.</param>
/// <param name="IgnoredColumns">Überschriften, die der Import nicht kennt.</param>
/// <param name="Rows">Zeilen.</param>
public sealed record PrinterImportPreview(IReadOnlyList<string> Columns, IReadOnlyList<string> IgnoredColumns, IReadOnlyList<PrinterImportRow> Rows)
{
    /// <summary>Alle Spalten, die der Import kennt.</summary>
    public IReadOnlyList<string> KnownColumns { get; } = PrinterImport.Columns;
}

/// <summary>Ergebnis je Zeile.</summary>
/// <param name="Line">Nummer in der Datei.</param>
/// <param name="Name">Name laut Datei.</param>
/// <param name="Action">Was geschehen ist.</param>
/// <param name="PrinterId">Drucker, wenn es geklappt hat.</param>
/// <param name="Error">Fehler.</param>
public sealed record PrinterImportItem(int Line, string Name, PrinterImportAction Action, string? PrinterId, ErrorInfo? Error);

/// <summary>Ergebnis des Imports.</summary>
/// <param name="Results">Zeilen.</param>
public sealed record PrinterImportResult(IReadOnlyList<PrinterImportItem> Results);

/// <summary>Liest Drucker aus einer Tabelle: erst prüfen und zeigen, dann übernehmen. Spalten tragen die Namen des Exports.</summary>
internal sealed class PrinterImport(Db db, PrinterService printers, PrinterCatalog catalog, ITexts texts)
{
    private const int MaxRows = 1000;

    /// <summary>Spalten von Import und Export. Überschriften: <c>printers.column.&lt;Name&gt;</c>.</summary>
    public static IReadOnlyList<string> Columns { get; } =
        ["name", "group", "connection", "address", "certificate", "language", "deviceProfile", "dpi", "manufacturer", "model", "location", "description", "tags", "printProfile", "enabled", "computer"];

    /// <summary>Feld der Eingabe zu einer Spalte, wo die Namen abweichen.</summary>
    private static readonly Dictionary<string, string> ColumnOfField = new(StringComparer.Ordinal)
    {
        ["groupId"] = "group", ["certificateSha256"] = "certificate", ["printProfileId"] = "printProfile", ["settingsSource"] = "printProfile", ["computerId"] = "computer",
    };

    public async Task<PrinterImportPreview> PreviewAsync(IAccess access, PrinterImportRequest request, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManage);
        var table = Read(request);
        var rows = await db.ReadAsync(r => CheckAsync(r, access, table, request), ct);
        return new PrinterImportPreview(table.Columns, table.Ignored, [.. rows.Select(r => new PrinterImportRow(r.Line, r.Action, r.Values, r.Errors.Fields))]);
    }

    public async Task<PrinterImportResult> RunAsync(IAccess access, PrinterImportRequest request, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManage);
        var table = Read(request);
        var rows = await db.ReadAsync(r => CheckAsync(r, access, table, request), ct);
        var wanted = request.Lines?.ToHashSet();
        var results = new List<PrinterImportItem>();
        foreach (var row in rows.Where(r => wanted?.Contains(r.Line) ?? r.Action != PrinterImportAction.Error))
        {
            var name = row.Values.GetValueOrDefault("name", "");
            try
            {
                if (row.Action == PrinterImportAction.Error) throw row.Errors.ToException();
                var printer = row.Existing is null ? await printers.CreateAsync(access, row.Input, ct) : await printers.UpdateAsync(access, row.Existing.Id, row.Input, row.Existing.Version, ct);
                results.Add(new PrinterImportItem(row.Line, name, row.Action, printer.Id, null));
            }
            catch (ApiException ex)
            {
                results.Add(new PrinterImportItem(row.Line, name, PrinterImportAction.Error, null, ex.ToInfo()));
            }
        }
        return new PrinterImportResult(results);
    }

    /// <summary>Auswahllisten für die Vorlage: Werte, die eine Spalte annimmt, in der Sprache der Datei. Gruppen nur, soweit der Fragende dort Drucker anlegen darf.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ChoicesAsync(IAccess access, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManage);
        var options = catalog.Options(language);
        return await db.ReadAsync(async r =>
        {
            var groups = await PrinterGroupTree.NodesAsync(r);
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["group"] = [.. groups.Where(g => access.HasPrinterGroup(g.Id, PrinterRight.Manage)).Select(g => PrinterGroupService.PathText(groups, g.Id)).Order(StringComparer.CurrentCultureIgnoreCase)],
                ["connection"] = [.. Enum.GetValues<PrinterConnection>().Where(c => c != PrinterConnection.Group).Select(c => texts.Get(language, $"printers.connection.{EnumText.Of(c)}"))],
                ["language"] = [.. options.Languages.Select(l => l.Name)],
                ["deviceProfile"] = [.. options.DeviceProfiles.Select(p => p.Name).Distinct()],
                ["dpi"] = [.. options.Resolutions.Select(d => d.ToString(CultureInfo.InvariantCulture))],
                ["printProfile"] = await r.QueryAsync<string>("SELECT name FROM printer_profiles ORDER BY name_key"),
                ["enabled"] = [texts.Get(language, "ui.common.yes"), texts.Get(language, "ui.common.no")],
            };
        }, ct);
    }

    private sealed record Table(IReadOnlyList<string> Columns, IReadOnlyList<string> Ignored, IReadOnlyList<(int Line, IReadOnlyDictionary<string, string> Values)> Rows);

    private sealed record CheckedRow(int Line, IReadOnlyDictionary<string, string> Values, PrinterInput Input, PrinterRow? Existing, Validation Errors)
    {
        public PrinterImportAction Action => !Errors.Ok ? PrinterImportAction.Error : Existing is null ? PrinterImportAction.Create : PrinterImportAction.Update;
    }

    private Table Read(PrinterImportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Text) && request.Workbook is not { Length: > 0 }) new Validation().Add("text", "common.required").ThrowIfInvalid();
        IReadOnlyList<CsvRow> rows;
        try
        {
            rows = request.Workbook is { Length: > 0 } workbook ? Xlsx.Read(workbook, MaxRows + 1) : Csv.Parse(request.Text!);
        }
        catch (FormatException) when (request.Workbook is { Length: > 0 })
        {
            throw PrinterErrors.ImportUnreadable.ForField("text", "printers.importWorkbook");
        }
        catch (FormatException)
        {
            throw PrinterErrors.ImportUnreadable.ForField("text", "printers.importQuotes");
        }
        var names = Headers();
        var columns = rows.Count == 0 ? [] : rows[0].Values.Select(h => names.GetValueOrDefault(NameKey.Of(h))).ToList();
        // Ohne diese Spalten ist es keine Druckerliste.
        if (!columns.Contains("name") || !columns.Contains("address")) throw PrinterErrors.ImportUnreadable.ForField("text", "printers.importColumns");
        if (rows.Count - 1 > MaxRows) throw PrinterErrors.ImportUnreadable.ForField("text", "common.tooMany", ("max", MaxRows));
        return new Table(
            [.. columns.OfType<string>().Distinct()],
            [.. rows[0].Values.Where((h, i) => columns[i] is null && h.Length > 0)],
            [.. rows.Skip(1).Select(r => (r.Number, Values(r)))]);

        IReadOnlyDictionary<string, string> Values(CsvRow row)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < Math.Min(columns.Count, row.Values.Count); i++)
            {
                if (columns[i] is { } column) values.TryAdd(column, row.Values[i].Trim());
            }
            return values;
        }
    }

    /// <summary>Überschriften in allen Sprachen, dazu die Namen der Spalten selbst.</summary>
    private Dictionary<string, string> Headers()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var column in Columns)
        {
            names.TryAdd(NameKey.Of(column), column);
            foreach (var language in ProductInfo.Languages) names.TryAdd(NameKey.Of(texts.Get(language, $"printers.column.{column}")), column);
        }
        return names;
    }

    private async Task<IReadOnlyList<CheckedRow>> CheckAsync(DbSession session, IAccess access, Table table, PrinterImportRequest request)
    {
        var update = request.UpdateExisting;
        var groups = await PrinterGroupTree.NodesAsync(session);
        var profiles = (await session.QueryAsync<ProfileRow>("SELECT id, name_key FROM printer_profiles")).ToDictionary(p => p.NameKey, p => p.Id, StringComparer.Ordinal);
        var computers = (await session.QueryAsync<Computers.ComputerRow>("SELECT * FROM computers")).Where(c => access.HasPrinterGroup(c.GroupId, PrinterRight.See)).ToDictionary(c => NameKey.Of(c.Name), c => c.Id, StringComparer.Ordinal);
        var existing = (await PrinterStore.QueryAsync(session, "1 = 1")).ToDictionary(p => NameKey.Of(p.Name), StringComparer.Ordinal);
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var addresses = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<CheckedRow>();
        foreach (var (line, values) in table.Rows)
        {
            var errors = new Validation();
            var key = NameKey.Of(values.GetValueOrDefault("name"));
            var old = existing.GetValueOrDefault(key);
            // Ein Drucker, den der Anfragende nicht sieht, darf nicht über den Import sichtbar werden; der Name ist trotzdem vergeben.
            if (old is not null && (!update || !access.HasPrinterGroup(old.GroupId, PrinterRight.See)))
            {
                errors.Add("name", "common.nameTaken");
                old = null;
            }
            var input = ToInput(values, old, groups, profiles, computers, errors);
            if (old is null && !string.IsNullOrEmpty(request.GroupId) && string.IsNullOrEmpty(values.GetValueOrDefault("group"))) input = input with { GroupId = request.GroupId };
            if (key.Length > 0 && !names.TryAdd(key, line)) errors.Add("name", "printers.importDuplicate", ("line", names[key]));
            try
            {
                var printer = await printers.ApplyAsync(session, access, old, input);
                if (printer.AddressKey is not null && !addresses.TryAdd(printer.AddressKey, line)) errors.Add("address", "printers.importDuplicate", ("line", addresses[printer.AddressKey]));
            }
            catch (ApiException ex) when (ex.Fields is not null)
            {
                foreach (var (field, list) in ex.Fields)
                {
                    var column = ColumnOfField.GetValueOrDefault(field, field);
                    // Was schon beim Lesen auffiel, nicht noch einmal als Folgefehler melden.
                    if (!errors.Fields.ContainsKey(column)) foreach (var error in list) errors.Add(column, error.Key, [.. (error.Args ?? new Dictionary<string, object?>()).Select(a => (a.Key, a.Value))]);
                }
            }
            catch (ApiException ex)
            {
                errors.Add("name", ex.Key, [.. ex.Args.Select(a => (a.Key, a.Value))]);
            }
            result.Add(new CheckedRow(line, values, input, old, errors));
        }
        return result;
    }

    /// <summary>Werte einer Zeile als Eingabe. Leere Zellen lassen beim Ändern den alten Wert stehen.</summary>
    private PrinterInput ToInput(IReadOnlyDictionary<string, string> values, PrinterRow? old, IReadOnlyList<HierarchyNode> groups, Dictionary<string, string> profiles, Dictionary<string, string> computers, Validation errors)
    {
        var input = new PrinterInput { Name = values.GetValueOrDefault("name", "") };
        string? Value(string column) => values.TryGetValue(column, out var text) && text.Length > 0 ? text : null;
        Optional<string?> Text(string column) => Value(column) is { } text ? new Optional<string?>(text, true) : default;

        input = input with { Address = Text("address"), CertificateSha256 = Text("certificate"), Manufacturer = Text("manufacturer"), Model = Text("model"), Location = Text("location"), Description = Text("description") };
        if (old is null && !input.Address.HasValue) input = input with { Address = "" };
        if (Value("connection") is { } connection)
        {
            if (Connection(connection) is { } way) input = input with { Connection = way };
            else errors.Add("connection", "common.unknownValue");
        }
        if (Value("group") is { } group)
        {
            if (PrinterGroupService.Resolve(groups, group) is { } id) input = input with { GroupId = id };
            else errors.Add("group", "printers.groupUnknown");
        }
        if (Value("computer") is { } computer)
        {
            if (computers.TryGetValue(NameKey.Of(computer), out var id)) input = input with { ComputerId = id };
            else errors.Add("computer", "printers.computerUnknown");
        }
        DeviceProfileOption? profile = null;
        if (Value("deviceProfile") is { } device)
        {
            profile = ProductInfo.Languages.SelectMany(l => catalog.Options(l).DeviceProfiles).FirstOrDefault(p => p.Id.Equals(device, StringComparison.OrdinalIgnoreCase) || NameKey.Of(p.Name) == NameKey.Of(device));
            if (profile is null) errors.Add("deviceProfile", "common.unknownValue");
            else input = input with { DeviceProfile = profile.Id };
        }
        if (Value("language") is { } speech)
        {
            if (Language(speech) is { } language) input = input with { Language = language };
            else errors.Add("language", "common.unknownValue");
        }
        else if (profile is not null) input = input with { Language = profile.Language };
        else if (old is null) errors.Add("language", "common.required");
        if (Value("dpi") is { } dpi)
        {
            if (int.TryParse(dpi, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) input = input with { Dpi = number };
            else errors.Add("dpi", "common.unknownValue");
        }
        if (Value("tags") is { } tags) input = input with { Tags = new Optional<IReadOnlyList<string>>(tags.Split([',', ';', '|'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), true) };
        if (Value("printProfile") is { } name)
        {
            if (profiles.TryGetValue(NameKey.Of(name), out var id)) input = input with { SettingsSource = PrinterSettingsSource.Profile, PrintProfileId = id };
            else errors.Add("printProfile", "printers.printProfileUnknown");
        }
        if (Value("enabled") is { } enabled)
        {
            if (Flag(enabled) is { } flag) input = input with { Enabled = flag };
            else errors.Add("enabled", "common.unknownValue");
        }
        return input;
    }

    private PrinterConnection? Connection(string text) =>
        Enum.GetValues<PrinterConnection>().Where(c => c != PrinterConnection.Group).Cast<PrinterConnection?>().FirstOrDefault(c => Means(text, EnumText.Of(c!.Value), $"printers.connection.{EnumText.Of(c.Value)}"));

    private PrinterLanguage? Language(string text)
    {
        var key = NameKey.Of(text);
        return ProductInfo.Languages.SelectMany(l => catalog.Options(l).Languages).FirstOrDefault(l => NameKey.Of(EnumText.Of(l.Id)) == key || NameKey.Of(l.Name) == key)?.Id;
    }

    private bool? Flag(string text) => text is "1" || Means(text, "true", "ui.common.yes") ? true : text is "0" || Means(text, "false", "ui.common.no") ? false : null;

    private bool Means(string text, string value, string textKey)
    {
        var key = NameKey.Of(text);
        return key == NameKey.Of(value) || ProductInfo.Languages.Any(l => key == NameKey.Of(texts.Get(l, textKey)));
    }

    private sealed class ProfileRow
    {
        public string Id { get; set; } = "";
        public string NameKey { get; set; } = "";
    }
}
