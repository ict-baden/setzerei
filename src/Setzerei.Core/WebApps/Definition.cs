// SPDX-License-Identifier: MIT
using Setzerei.Core.Security;

namespace Setzerei.Core.WebApps;

/// <summary>Art einer Quelle.</summary>
public enum WebAppSourceKind
{
    /// <summary>Eine Vorlage.</summary>
    File,

    /// <summary>Alle Vorlagen eines Ordners, auch künftige.</summary>
    Folder,
}

/// <summary>Woher die Vorlagen einer Anwendung kommen.</summary>
/// <param name="Kind">Vorlage oder Ordner.</param>
/// <param name="Id">Kennung in der Ablage; Umbenennen und Verschieben ändern nichts.</param>
public sealed record WebAppSource(WebAppSourceKind Kind, string Id)
{
    /// <summary>Bei einem Ordner auch alles darunter.</summary>
    public bool Subfolders { get; init; } = true;
}

/// <summary>Woher die erlaubten Drucker kommen.</summary>
public enum WebAppPrinterMode
{
    /// <summary>Aus der Liste der Anwendung; ein einziger Eintrag ist der feste Drucker.</summary>
    List,

    /// <summary>Alle, auf denen die Person nach ihren eigenen Rechten drucken darf.</summary>
    Own,

    /// <summary>Die des Arbeitsplatzes, an dem sie steht; an anderen Geräten die Liste.</summary>
    Station,
}

/// <summary>Erlaubte Drucker einer Anwendung.</summary>
public sealed record WebAppPrinters
{
    /// <summary>Herkunft.</summary>
    public WebAppPrinterMode Mode { get; init; }

    /// <summary>Einzelne Drucker und Verbünde.</summary>
    public IReadOnlyList<string> PrinterIds { get; init; } = [];

    /// <summary>Druckergruppen samt Untergruppen, auch künftige Drucker darin.</summary>
    public IReadOnlyList<string> GroupIds { get; init; } = [];

    /// <summary>Vorausgewählt, wenn nichts Näheres gilt.</summary>
    public string? DefaultId { get; init; }
}

/// <summary>Wie ein Feld in der Maske erscheint.</summary>
public enum WebAppFieldMode
{
    /// <summary>Eingabefeld.</summary>
    Ask,

    /// <summary>Sichtbar, aber nicht änderbar.</summary>
    ReadOnly,

    /// <summary>Nicht sichtbar.</summary>
    Hidden,
}

/// <summary>Angaben der Anwendung zu einer Variablen; die Reihenfolge der Liste ist die der Maske.</summary>
public sealed record WebAppField
{
    /// <summary>Name der Variablen in den Vorlagen, ohne Rücksicht auf Groß- und Kleinschreibung.</summary>
    public string Name { get; init; } = "";

    /// <summary>Beschriftung; leer = wie in der Vorlage.</summary>
    public string? Label { get; init; }

    /// <summary>Hilfetext unter dem Feld.</summary>
    public string? Help { get; init; }

    /// <summary>Darstellung.</summary>
    public WebAppFieldMode Mode { get; init; }

    /// <summary>Muss ausgefüllt sein, auch wenn die Vorlage das nicht verlangt.</summary>
    public bool Required { get; init; }

    /// <summary>Vorgabe bzw. fester Wert; <c>null</c> = wie in der Vorlage.</summary>
    public string? Value { get; init; }

    /// <summary>Nur diese Werte; leer = wie in der Vorlage.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>Auswahl aus einer Datenverbindung.</summary>
    public WebAppLookup? Lookup { get; init; }
}

/// <summary>Zuordnung einer Spalte zu einem Feld.</summary>
public sealed record WebAppColumn(string Column, string Field);

/// <summary>Einschränkung auf Zeilen, deren Spalte den Wert eines Felds oder einen festen Wert hat.</summary>
/// <param name="Column">Spalte der Tabelle.</param>
/// <param name="Field">Feld, dessen Wert gilt; leer, wenn <paramref name="Value"/> gesetzt ist.</param>
/// <param name="Value">Fester Wert; <c>null</c> = der des Felds.</param>
public sealed record WebAppFilter(string Column, string? Field = null, string? Value = null);

/// <summary>Auswahlliste aus einer Datenverbindung.</summary>
public sealed record WebAppLookup
{
    /// <summary>Datenverbindung.</summary>
    public string ConnectionId { get; init; } = "";

    /// <summary>Tabelle oder Arbeitsblatt; bei Textdateien leer.</summary>
    public string? Table { get; init; }

    /// <summary>Spalte mit dem Wert des Felds.</summary>
    public string Column { get; init; } = "";

    /// <summary>Spalte, die daneben erklärt, was gemeint ist.</summary>
    public string? LabelColumn { get; init; }

    /// <summary>Nur Zeilen, deren Spalte den Wert eines anderen Felds oder einen festen Wert hat (abhängige Auswahl).</summary>
    public IReadOnlyList<WebAppFilter> Filters { get; init; } = [];

    /// <summary>Weitere Felder, die der gewählte Eintrag ausfüllt.</summary>
    public IReadOnlyList<WebAppColumn> Fill { get; init; } = [];

    /// <summary>Nur Werte, die es dort gibt.</summary>
    public bool Strict { get; init; } = true;
}

/// <summary>Datensätze zur Auswahl; je Satz ein Etikett.</summary>
public sealed record WebAppRecords
{
    /// <summary>Datenverbindung.</summary>
    public string ConnectionId { get; init; } = "";

    /// <summary>Tabelle oder Arbeitsblatt; bei Textdateien leer.</summary>
    public string? Table { get; init; }

    /// <summary>Spalte, die einen Satz eindeutig benennt.</summary>
    public string KeyColumn { get; init; } = "";

    /// <summary>Angezeigte Spalten.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>Welche Spalte welches Feld füllt. Ist ein solches Feld für jemanden fest, sieht er nur Sätze mit diesem Wert.</summary>
    public IReadOnlyList<WebAppColumn> Fields { get; init; } = [];

    /// <summary>Nur Sätze, deren Spalte den Wert eines Felds oder einen festen Wert hat.</summary>
    public IReadOnlyList<WebAppFilter> Filters { get; init; } = [];

    /// <summary>Spalte mit der Stückzahl: vorgeschlagen, wenn die Anwendung danach fragt, sonst verbindlich.</summary>
    public string? QuantityColumn { get; init; }
}

/// <summary>Was nach dem Drucken mit der Maske geschieht.</summary>
public enum WebAppAfterPrint
{
    /// <summary>Werte bleiben stehen.</summary>
    Keep,

    /// <summary>Die Maske beginnt wieder mit den Vorgaben.</summary>
    Clear,

    /// <summary>Zurück zur Auswahl der Vorlage.</summary>
    Choose,
}

/// <summary>Verhalten beim Drucken.</summary>
public sealed record WebAppOptions
{
    /// <summary>Stückzahl abfragen.</summary>
    public bool AskQuantity { get; init; } = true;

    /// <summary>Vorgegebene Stückzahl; bei Datensätzen je Satz, wenn keine Spalte sie nennt.</summary>
    public int Quantity { get; init; } = 1;

    /// <summary>Größte Zahl von Etiketten je Auftrag, über alle Datensätze und Kopien.</summary>
    public int MaxLabels { get; init; } = 500;

    /// <summary>Kopien abfragen.</summary>
    public bool AskCopies { get; init; }

    /// <summary>Felder der Vorlage, die hier nicht aufgeführt sind, trotzdem zeigen.</summary>
    public bool ShowOtherFields { get; init; } = true;

    /// <summary>Vorschau zeigen.</summary>
    public bool Preview { get; init; } = true;

    /// <summary>Eigene letzte Aufträge zeigen und nachdrucken lassen.</summary>
    public bool Reprint { get; init; }

    /// <summary>Werte der Etiketten im Verlauf aufheben.</summary>
    public bool RecordValues { get; init; } = true;

    /// <summary>Nach dem letzten Feld gleich drucken: Beim Scannen genügt so der Barcode.</summary>
    public bool PrintAfterLastField { get; init; }

    /// <summary>Barcode, der wie der Druckknopf wirkt; <c>null</c> = keiner.</summary>
    public string? PrintCode { get; init; }

    /// <summary>Was danach geschieht.</summary>
    public WebAppAfterPrint AfterPrint { get; init; } = WebAppAfterPrint.Clear;
}

/// <summary>Alles, was eine Anwendung ausmacht. Als Entwurf änderbar; wirksam ist der veröffentlichte Stand.</summary>
public sealed record WebAppDefinition
{
    /// <summary>Vorlagen.</summary>
    public IReadOnlyList<WebAppSource> Sources { get; init; } = [];

    /// <summary>Auch Stände drucken, die noch nicht veröffentlicht sind.</summary>
    public bool Drafts { get; init; }

    /// <summary>Drucker.</summary>
    public WebAppPrinters Printers { get; init; } = new();

    /// <summary>Eingabemaske.</summary>
    public IReadOnlyList<WebAppField> Fields { get; init; } = [];

    /// <summary>Datensätze zur Auswahl; <c>null</c> = keine.</summary>
    public WebAppRecords? Records { get; init; }

    /// <summary>Verhalten.</summary>
    public WebAppOptions Options { get; init; } = new();

    /// <summary>Nur aus diesen Netzen; <c>null</c> = von überall.</summary>
    public IReadOnlyList<string>? Networks { get; init; }
}

/// <summary>Form und Grenzen einer Beschreibung. Ob es Vorlagen, Drucker und Verbindungen gibt, prüft <see cref="WebAppChecks"/>.</summary>
internal static class WebAppRules
{
    public const int MaxSources = 200;
    public const int MaxFields = 100;
    public const int MaxLabelsLimit = 10_000;
    private const int MaxChoices = 500;
    private const int MaxValue = 2000;

    /// <summary>Bereinigte Beschreibung; Fehler stehen unter <paramref name="path"/>.</summary>
    public static WebAppDefinition Clean(WebAppDefinition input, Validation v, string path)
    {
        input = Complete(input);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (input.Sources.Count > MaxSources) v.Add($"{path}.sources", "common.tooMany", ("max", MaxSources));
        if (input.Fields.Count > MaxFields) v.Add($"{path}.fields", "common.tooMany", ("max", MaxFields));
        var fields = new List<WebAppField>();
        for (var i = 0; i < Math.Min(input.Fields.Count, MaxFields); i++)
        {
            var field = Field(input.Fields[i], v, $"{path}.fields[{i}]");
            if (field.Name.Length > 0 && !names.Add(field.Name)) v.Add($"{path}.fields[{i}].name", "webapps.fieldTwice", ("name", field.Name));
            fields.Add(field);
        }
        var options = input.Options;
        v.Range($"{path}.options.maxLabels", options.MaxLabels, 1, MaxLabelsLimit);
        if (options.MaxLabels is >= 1 and <= MaxLabelsLimit) v.Range($"{path}.options.quantity", options.Quantity, 1, options.MaxLabels);
        return input with
        {
            Sources = [.. input.Sources.Where(s => !string.IsNullOrWhiteSpace(s.Id)).DistinctBy(s => (s.Kind, s.Id)).Select(s => s.Kind == WebAppSourceKind.File ? s with { Subfolders = true } : s)],
            Printers = Printers(input.Printers, v, $"{path}.printers"),
            Fields = fields,
            Records = input.Records is { } records ? Records(records, v, $"{path}.records") : null,
            Options = options with { PrintCode = v.Text($"{path}.options.printCode", options.PrintCode, 100) },
            Networks = Networks(input.Networks, v, $"{path}.networks"),
        };
    }

    /// <summary>Ausdrücklich leere Angaben (<c>null</c>) gelten wie fehlende.</summary>
    private static WebAppDefinition Complete(WebAppDefinition input) => input with
    {
        Sources = List(input.Sources),
        Fields = [.. List(input.Fields).Select(f => f with { Choices = f.Choices ?? [], Lookup = f.Lookup is { } l ? l with { Filters = List(l.Filters), Fill = List(l.Fill) } : null })],
        Printers = input.Printers ?? new(),
        Options = input.Options ?? new(),
        Records = input.Records is { } r ? r with { Columns = r.Columns ?? [], Fields = List(r.Fields), Filters = List(r.Filters) } : null,
    };

    private static IReadOnlyList<T> List<T>(IReadOnlyList<T>? items) where T : class => [.. (items ?? []).Where(i => i is not null)];

    /// <summary>Drucker ohne Doppelte; die Vorauswahl muss dazugehören.</summary>
    private static WebAppPrinters Printers(WebAppPrinters input, Validation v, string path)
    {
        var printers = input with { PrinterIds = Ids(input.PrinterIds), GroupIds = Ids(input.GroupIds), DefaultId = string.IsNullOrWhiteSpace(input.DefaultId) ? null : input.DefaultId };
        if (printers.PrinterIds.Count + printers.GroupIds.Count > 500) v.Add($"{path}.printerIds", "common.tooMany", ("max", 500));
        // Zu einer Gruppe gehört der vorausgewählte Drucker vielleicht; das zeigt sich erst beim Öffnen und schadet dann nicht.
        if (printers.DefaultId is { } id && printers.GroupIds.Count == 0 && !printers.PrinterIds.Contains(id)) printers = printers with { DefaultId = null };
        return printers;
    }

    private static WebAppField Field(WebAppField input, Validation v, string path)
    {
        var choices = input.Choices.Select(c => c?.Trim() ?? "").Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (choices.Count > MaxChoices) v.Add($"{path}.choices", "common.tooMany", ("max", MaxChoices));
        if (input.Value?.Length > MaxValue) v.Add($"{path}.value", "common.tooLong", ("max", MaxValue));
        var value = string.IsNullOrEmpty(input.Value) ? null : input.Value;
        if (choices.Count > 0 && value is not null && !choices.Contains(value, StringComparer.Ordinal)) v.Add($"{path}.value", "webapps.valueNotInChoices");
        return input with
        {
            Name = v.Required($"{path}.name", input.Name),
            Label = v.Text($"{path}.label", input.Label),
            Help = v.Text($"{path}.help", input.Help, 500),
            Value = value,
            Choices = choices,
            // Was niemand eingibt, kann auch niemand vergessen
            Required = input.Required && input.Mode == WebAppFieldMode.Ask,
            Lookup = input.Lookup is { } lookup ? Lookup(lookup, v, $"{path}.lookup") : null,
        };
    }

    private static WebAppLookup Lookup(WebAppLookup input, Validation v, string path) => input with
    {
        ConnectionId = v.Required($"{path}.connectionId", input.ConnectionId),
        Table = v.Text($"{path}.table", input.Table, 300),
        Column = v.Required($"{path}.column", input.Column, 300),
        LabelColumn = v.Text($"{path}.labelColumn", input.LabelColumn, 300),
        Filters = Filters(input.Filters, v, $"{path}.filters"),
        Fill = Columns(input.Fill, v, $"{path}.fill"),
    };

    private static WebAppRecords Records(WebAppRecords input, Validation v, string path)
    {
        var records = input with
        {
            ConnectionId = v.Required($"{path}.connectionId", input.ConnectionId),
            Table = v.Text($"{path}.table", input.Table, 300),
            KeyColumn = v.Required($"{path}.keyColumn", input.KeyColumn, 300),
            Columns = [.. input.Columns.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)],
            Fields = Columns(input.Fields, v, $"{path}.fields"),
            Filters = Filters(input.Filters, v, $"{path}.filters"),
            QuantityColumn = v.Text($"{path}.quantityColumn", input.QuantityColumn, 300),
        };
        if (records.Columns.Count > 12) v.Add($"{path}.columns", "common.tooMany", ("max", 12));
        if (records.Fields.Count == 0) v.Add($"{path}.fields", "webapps.recordsWithoutField");
        // Der Satz selbst kann nicht bestimmen, welche Sätze es zur Auswahl gibt.
        for (var i = 0; i < records.Filters.Count; i++)
        {
            if (records.Filters[i].Field is { } name && records.Fields.Any(f => string.Equals(f.Field, name, StringComparison.OrdinalIgnoreCase))) v.Add($"{path}.filters[{i}].field", "webapps.filterFromRecord", ("name", name));
        }
        return records;
    }

    /// <summary>Einschränkungen: je Zeile entweder ein Feld oder ein fester Wert.</summary>
    private static IReadOnlyList<WebAppFilter> Filters(IReadOnlyList<WebAppFilter> input, Validation v, string path)
    {
        if (input.Count > MaxFields) v.Add(path, "common.tooMany", ("max", MaxFields));
        var filters = new List<WebAppFilter>();
        for (var i = 0; i < Math.Min(input.Count, MaxFields); i++)
        {
            var (column, field, value) = input[i];
            if (value?.Length > MaxValue) v.Add($"{path}[{i}].value", "common.tooLong", ("max", MaxValue));
            column = v.Required($"{path}[{i}].column", column, 300);
            filters.Add(string.IsNullOrEmpty(value) ? new WebAppFilter(column, v.Required($"{path}[{i}].field", field)) : new WebAppFilter(column, null, value));
        }
        return filters;
    }

    private static IReadOnlyList<WebAppColumn> Columns(IReadOnlyList<WebAppColumn> input, Validation v, string path)
    {
        if (input.Count > MaxFields) v.Add(path, "common.tooMany", ("max", MaxFields));
        return [.. input.Take(MaxFields).Select((c, i) => new WebAppColumn(v.Required($"{path}[{i}].column", c.Column, 300), v.Required($"{path}[{i}].field", c.Field)))];
    }

    private static IReadOnlyList<string>? Networks(IReadOnlyList<string>? input, Validation v, string path)
    {
        if (input is null) return null;
        var networks = input.Select(n => n?.Trim() ?? "").Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // Eine leere Liste hieße „nirgends“; gemeint ist dann meist „überall“. Das soll niemand raten müssen.
        if (networks.Count == 0) v.Add(path, "webapps.networksEmpty");
        if (networks.Count > 100) v.Add(path, "common.tooMany", ("max", 100));
        foreach (var network in networks.Where(n => !Security.Networks.IsValid(n))) v.Add(path, "common.networkInvalid", ("value", network));
        return networks;
    }

    /// <summary>Kennungen ohne Leeres und Doppeltes.</summary>
    public static IReadOnlyList<string> Ids(IEnumerable<string>? ids) => [.. (ids ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal)];
}
