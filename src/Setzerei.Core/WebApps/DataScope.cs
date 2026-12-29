// SPDX-License-Identifier: MIT
namespace Setzerei.Core.WebApps;

/// <summary>
/// Was eine Beschreibung aus Datenverbindungen zeigt und druckt. Wer keine Datenverbindungen verwalten darf, kann eine Anwendung gestalten, aber nicht
/// mehr Daten freigeben als bisher: weder andere Spalten noch durch einen weggelassenen Filter, einen anderen festen Wert oder ein Feld, das vorher
/// verborgen war. Beschriftung, Reihenfolge, Hilfe und zusätzliche Filter auf schon benutzte Spalten bleiben erlaubt.
/// </summary>
internal static class DataScope
{
    /// <summary>
    /// Alles, was <paramref name="after"/> liest, war schon in einem der bekannten Stände zu sehen. Verglichen wird mit jedem Stand für sich: Ein Filter aus
    /// dem einen und eine Spalte aus dem anderen ergäben sonst etwas, das nie jemand freigegeben hat.
    /// </summary>
    /// <param name="known">Schon freigegebene Stände.</param>
    /// <param name="after">Neuer Stand.</param>
    /// <param name="locked">Felder, die für Berechtigte fest sind; sie schränken Datensätze ein, die sie sonst füllten.</param>
    public static bool Within(IReadOnlyList<WebAppDefinition> known, WebAppDefinition after, IReadOnlySet<string> locked)
    {
        var fields = after.Fields.Where(f => f.Lookup is not null);
        return fields.All(f => known.Any(k => Field(k, f.Name) is { Lookup: { } old } before && Within(k, before, old, after, f, f.Lookup!)))
            && (after.Records is not { } records || known.Any(k => k.Records is { } old && Within(k, old, after, records, locked)));
    }

    /// <summary>
    /// Werte der Berechtigten gelten sofort und bestimmen mit, welche Daten jemand sieht. Ohne Recht an Datenverbindungen lässt sich nur vergeben, was an
    /// dieser Anwendung schon jemand hat. Ob ein neuer fester Wert enger ist oder erst etwas sichtbar macht, hängt von den Vorlagen ab; deshalb zählt
    /// jeder als Änderung.
    /// </summary>
    /// <param name="definitions">Entwurf und veröffentlichter Stand.</param>
    /// <param name="before">Bisherige Werte je Berechtigtem.</param>
    /// <param name="after">Neue Werte je Berechtigtem.</param>
    public static bool Within(IReadOnlyList<WebAppDefinition> definitions, IReadOnlyList<IReadOnlyList<WebAppMemberValue>> before, IReadOnlyList<IReadOnlyList<WebAppMemberValue>> after)
    {
        foreach (var definition in definitions)
        {
            foreach (var name in FilterFields(definition))
            {
                var open = Mode(definition, name) == WebAppFieldMode.Ask;
                var known = before.Select(v => State(v, name, open)).ToHashSet();
                // Der Stand ohne eigenen Wert ist der der Anwendung; fehlt auch dort einer, erscheint gar nichts.
                if (before.Count == 0 || (!open && Field(definition, name)?.Value is null && Origins(definition, name).Count == 0)) known.Add(null);
                if (!after.All(v => known.Contains(State(v, name, open)))) return false;
            }
        }
        return true;
    }

    /// <summary>Felder, die für irgendeinen Berechtigten fest sind.</summary>
    public static IReadOnlySet<string> Locked(IEnumerable<IReadOnlyList<WebAppMemberValue>> members) => members.SelectMany(v => v).Where(v => v.Locked).Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Wert, der für einen Berechtigten feststeht. In offenen Feldern ist ein nicht gesperrter Wert nur ein Vorschlag.</summary>
    private static string? State(IReadOnlyList<WebAppMemberValue> values, string name, bool open) => values.FirstOrDefault(v => Same(v.Name, name)) is { } own && (own.Locked || !open) ? own.Value : null;

    /// <summary>Felder, deren Werte bestimmen, welche Zeilen jemand sieht: Filter, feste Auswahlen und was Datensätze füllen.</summary>
    private static IEnumerable<string> FilterFields(WebAppDefinition d) =>
        d.Fields.SelectMany(f => f.Lookup?.Filters ?? []).Concat(d.Records?.Filters ?? []).Select(f => f.Field).OfType<string>()
            .Concat(d.Records?.Fields.Select(f => f.Field) ?? []).Concat(d.Fields.Where(f => f is { Lookup: not null, Mode: not WebAppFieldMode.Ask }).Select(f => f.Name)).Distinct(StringComparer.OrdinalIgnoreCase);

    private static bool Within(WebAppDefinition before, WebAppField oldField, WebAppLookup old, WebAppDefinition after, WebAppField field, WebAppLookup lookup) =>
        SameTable(old.ConnectionId, old.Table, lookup.ConnectionId, lookup.Table)
        && Same(old.Column, lookup.Column)
        && (lookup.LabelColumn is null || Same(old.LabelColumn, lookup.LabelColumn) || Same(old.Column, lookup.LabelColumn))
        && Exposure(field.Mode) <= Exposure(oldField.Mode)
        && (oldField.Mode == WebAppFieldMode.Ask || field.Value == oldField.Value) // der feste Wert ist die Wahl der Zeile
        && Pairs(before, old.Fill, after, lookup.Fill)
        && Filtered(before, old.Filters, after, lookup.Filters, [old.Column, old.LabelColumn, .. old.Fill.Select(c => c.Column)]);

    private static bool Within(WebAppDefinition before, WebAppRecords old, WebAppDefinition after, WebAppRecords records, IReadOnlySet<string> locked)
    {
        var shown = Shown(old).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return SameTable(old.ConnectionId, old.Table, records.ConnectionId, records.Table)
            && Shown(records).All(shown.Contains)
            && records.Fields.All(c => old.Fields.Any(o => Same(o.Column, c.Column) && Same(o.Field, c.Field)))
            && old.Fields.Where(o => locked.Contains(o.Field)).All(o => records.Fields.Any(c => Same(o.Column, c.Column) && Same(o.Field, c.Field)))
            && Filtered(before, old.Filters, after, records.Filters, [.. shown, .. old.Fields.Select(c => c.Column)]);
    }

    /// <summary>Spalten, die ein Bediener in der Liste der Datensätze sieht.</summary>
    private static IEnumerable<string> Shown(WebAppRecords r) => WebAppRuntime.ShownColumns(r).Append(r.KeyColumn).Concat(r.QuantityColumn is { } q ? [q] : []);

    /// <summary>Jede Spalte füllt dasselbe Feld wie bisher, und das Feld ist nicht sichtbarer geworden.</summary>
    private static bool Pairs(WebAppDefinition before, IReadOnlyList<WebAppColumn> old, WebAppDefinition after, IReadOnlyList<WebAppColumn> current) =>
        current.All(c => old.Any(o => Same(o.Column, c.Column) && Same(o.Field, c.Field)) && (Mode(after, c.Field) == WebAppFieldMode.Hidden || Mode(before, c.Field) != WebAppFieldMode.Hidden));

    /// <summary>Kein bisheriger Filter fehlt, keiner lässt mehr zu, und neue fragen nur nach Spalten, die schon benutzt wurden: Sonst ließen sich Werte ausprobieren.</summary>
    private static bool Filtered(WebAppDefinition before, IReadOnlyList<WebAppFilter> old, WebAppDefinition after, IReadOnlyList<WebAppFilter> current, IReadOnlyList<string?> used) =>
        old.All(o => current.Any(c => Same(o.Column, c.Column) && o.Value == c.Value && Same(o.Field, c.Field) && (o.Field is not { } name || Source(before, after, name))))
        && current.All(c => used.Concat(old.Select(o => o.Column)).Any(u => Same(u, c.Column)));

    /// <summary>Das Feld, nach dem gefiltert wird, bekommt seinen Wert wie bisher und ist nicht offener geworden.</summary>
    private static bool Source(WebAppDefinition before, WebAppDefinition after, string name) =>
        Field(before, name)?.Value == Field(after, name)?.Value
        && (Mode(after, name) != WebAppFieldMode.Ask || Mode(before, name) == WebAppFieldMode.Ask)
        && Origins(after, name).SetEquals(Origins(before, name));

    /// <summary>Listen, deren Einträge dieses Feld füllen.</summary>
    private static HashSet<string> Origins(WebAppDefinition d, string name) =>
        [.. d.Fields.Where(f => f.Lookup is not null).SelectMany(f => f.Lookup!.Fill.Where(c => Same(c.Field, name)).Select(c => $"{f.Name}\n{f.Lookup.ConnectionId}\n{f.Lookup.Table}\n{f.Lookup.Column}\n{c.Column}".ToUpperInvariant()))];

    private static WebAppField? Field(WebAppDefinition d, string name) => d.Fields.FirstOrDefault(f => Same(f.Name, name));

    /// <summary>Darstellung eines Felds; nicht aufgeführte erscheinen, wenn die Anwendung das will.</summary>
    private static WebAppFieldMode Mode(WebAppDefinition d, string name) => Field(d, name)?.Mode ?? (d.Options.ShowOtherFields ? WebAppFieldMode.Ask : WebAppFieldMode.Hidden);

    /// <summary>Wie viel ein Bediener sieht: nichts, den einen Wert, die ganze Liste.</summary>
    private static int Exposure(WebAppFieldMode mode) => mode switch { WebAppFieldMode.Hidden => 0, WebAppFieldMode.ReadOnly => 1, _ => 2 };

    private static bool SameTable(string connection, string? table, string otherConnection, string? otherTable) => connection == otherConnection && Same(table ?? "", otherTable ?? "");

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
