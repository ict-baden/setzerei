// SPDX-License-Identifier: MIT
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Plakette.Core.Data;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Automation;

/// <summary>
/// Text mit Feldern in geschweiften Klammern. Anders als in einer Vorlage darf ein Feldname jedes Zeichen enthalten, weil Spalten fremder Dateien
/// „Art.-Nr.“ oder <c>order.items.sku</c> heißen; <c>{{</c> und <c>}}</c> sind einzelne Klammern, <c>&lt;HT&gt;</c> und Verwandte Sonderzeichen.
/// </summary>
internal static class FieldText
{
    /// <summary>Setzt die Felder ein.</summary>
    public static string Render(string text, IReadOnlyDictionary<string, string> values)
    {
        var result = new StringBuilder();
        foreach (var (isField, part) in Parts(text))
        {
            result.Append(!isField ? SpecialCharacters.Decode(part) : values.TryGetValue(part, out var value) ? value : throw AutomationErrors.FieldMissing.With(("field", part)));
        }
        return result.ToString();
    }

    /// <summary>Verwendete Felder.</summary>
    public static IReadOnlyList<string> Fields(string? text) => [.. Parts(text ?? "").Where(p => p.IsField).Select(p => p.Text).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Klammern gehen auf.</summary>
    public static bool IsValid(string? text)
    {
        try
        {
            return Parts(text ?? "").All(p => !p.IsField || p.Text.Length > 0);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static List<(bool IsField, string Text)> Parts(string text)
    {
        var parts = new List<(bool, string)>();
        var literal = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '{' or '}' && i + 1 < text.Length && text[i + 1] == c)
            {
                literal.Append(c);
                i++;
            }
            else if (c == '}') throw new FormatException("}");
            else if (c == '{')
            {
                var close = text.IndexOf('}', i + 1);
                if (close < 0) throw new FormatException("{");
                if (literal.Length > 0) parts.Add((false, literal.ToString()));
                literal.Clear();
                parts.Add((true, text[(i + 1)..close].Trim()));
                i = close;
            }
            else literal.Append(c);
        }
        if (literal.Length > 0) parts.Add((false, literal.ToString()));
        return parts;
    }
}

/// <summary>
/// Formel über Felder. In eckigen Klammern darf ein Feld heißen, wie es will; die Formelsprache kennt nur einfache Namen und bekommt deshalb
/// Ersatznamen.
/// </summary>
internal sealed class FieldFormula
{
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _text;
    private readonly IReadOnlyCollection<string> _names;

    private FieldFormula(IFormulaEngine engine, string formula)
    {
        var text = new StringBuilder(formula.Length);
        for (var i = 0; i < formula.Length; i++)
        {
            var end = formula[i] switch { '"' => formula.IndexOf('"', i + 1), '[' => formula.IndexOf(']', i + 1), _ => i };
            if (end < 0) end = formula.Length - 1; // den Fehler meldet die Formelsprache
            if (formula[i] == '[' && formula[end] == ']' && formula[(i + 1)..end].Trim() is { Length: > 0 } name)
            {
                if (!_aliases.TryGetValue(name, out var alias)) _aliases[name] = alias = $"_setzerei_{_aliases.Count + 1}";
                text.Append('[').Append(alias).Append(']');
            }
            else text.Append(formula, i, end - i + 1);
            i = end;
        }
        _text = text.ToString();
        var names = engine.Check(_text, []).ReferencedNames;
        Error = engine.Check(_text, [.. names]).Error;
        _names = [.. names.Where(n => !_aliases.ContainsValue(n))];
    }

    /// <summary>Schreibfehler; ob es die Felder gibt, weiß erst die Eingabe.</summary>
    public string? Error { get; }

    /// <summary>Verwendete Felder.</summary>
    public IEnumerable<string> Fields => _aliases.Keys.Concat(_names);

    /// <summary>Zerlegt eine Formel.</summary>
    public static FieldFormula Parse(string formula) => new(Engine(formula), formula);

    /// <summary>Rechnet.</summary>
    public string Compute(string formula, IReadOnlyDictionary<string, string> values, DateTimeOffset now, CancellationToken ct)
    {
        var used = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [FormulaEngine.JobTimeKey] = now.ToString("o", CultureInfo.InvariantCulture) };
        foreach (var (name, alias) in _aliases) used[alias] = Value(name);
        foreach (var name in _names) used[name] = Value(name);
        var result = Engine(formula).Evaluate(_text, used, ct);
        return result.Value ?? throw AutomationErrors.FormulaFailed.With(("formula", formula), ("detail", result.Error));

        string Value(string name) => values.TryGetValue(name, out var value) ? value : throw AutomationErrors.FieldMissing.With(("field", name));
    }

    private static IFormulaEngine Engine(string formula) => FormulaEngines.Current ?? throw AutomationErrors.FormulaFailed.With(("formula", formula), ("detail", ""));
}

/// <summary>Felder eines Datensatzes und darunter die Angaben des Servers; Namen ohne Rücksicht auf Groß-/Kleinschreibung.</summary>
internal sealed class LayeredValues(IReadOnlyDictionary<string, string> record, IReadOnlyDictionary<string, string> system) : IReadOnlyDictionary<string, string>
{
    public IEnumerable<string> Keys => record.Keys.Concat(system.Keys.Where(k => !record.ContainsKey(k)));

    public IEnumerable<string> Values => Keys.Select(k => this[k]);

    public int Count => Keys.Count();

    public string this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);

    public bool ContainsKey(string key) => record.ContainsKey(key) || system.ContainsKey(key);

    /// <summary>Der Wert war in den Daten eine echte Zahl, kein Text.</summary>
    public bool IsNumber(string key) => record is ValueRecord known && known.IsNumber(key);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value) => record.TryGetValue(key, out value) || system.TryGetValue(key, out value);

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Keys.Select(k => KeyValuePair.Create(k, this[k])).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Angaben, die der Server zu jeder Eingabe kennt. Ihre Namen beginnen mit <c>$</c>, damit sie keinem Feld in die Quere kommen.</summary>
internal static class SystemFields
{
    public const string File = "$file", Sender = "$sender", Subject = "$subject", Now = "$now", Date = "$date", Time = "$time", Run = "$run", Automation = "$automation", Record = "$record", Records = "$records";
    public const string Result = "$result", Labels = "$labels", Jobs = "$jobs", Error = "$error", ErrorCode = "$errorCode";

    /// <summary>Bei jedem Druck verfügbar.</summary>
    public static IReadOnlyList<string> All { get; } = [File, Sender, Subject, Now, Date, Time, Run, Automation, Record, Records];

    /// <summary>Zusätzlich in Rückmeldungen.</summary>
    public static IReadOnlyList<string> Outcome { get; } = [Result, Labels, Jobs, Error, ErrorCode];
}

/// <summary>Wertet Regeln und Bedingungen aus. Gilt für eine Eingabe und merkt sich so lange, was die Ersetzungstabellen ergaben.</summary>
internal sealed class ValueResolver(IReplacements? replacements, CultureInfo culture, DateTimeOffset now, NumberStyle numbers, CancellationToken ct)
{
    private readonly Dictionary<(string Table, string Value), string> _replaced = [];
    private readonly Dictionary<string, FieldFormula> _formulas = new(StringComparer.Ordinal);

    /// <summary>Wert einer Regel.</summary>
    public async ValueTask<string> ResolveAsync(ValueRule rule, LayeredValues values)
    {
        var value = rule.Kind switch
        {
            ValueKind.Field => values.TryGetValue(rule.Source, out var found) ? found : throw AutomationErrors.FieldMissing.With(("field", rule.Source)),
            ValueKind.Formula => Compute(rule.Source, values),
            _ => FieldText.Render(rule.Source, values),
        };
        if (rule.Trim) value = value.Trim();
        if (rule.DropControl) value = new string([.. value.Where(c => !char.IsControl(c))]);
        if (!string.IsNullOrEmpty(rule.Replacements)) value = await ReplaceAsync(rule.Replacements, value);
        value = rule.Case switch { LetterCase.Upper => value.ToUpper(culture), LetterCase.Lower => value.ToLower(culture), _ => value };
        if (rule.MaxLength is { } max) value = Cut(value, max);
        return value.Length == 0 && rule.WhenEmpty is { } fallback ? fallback : value;
    }

    /// <summary>Ganze Zahl in Grenzen; <c>12,00</c> gilt als 12, <c>12,5</c> nicht.</summary>
    public async ValueTask<int> WholeAsync(ValueRule rule, LayeredValues values, string label, int min, int max) =>
        Numbers.Whole(await ResolveAsync(rule, values), rule.Kind == ValueKind.Field ? rule.Source : new LocalizedText(label), min, max, IsNumber(rule, values) ? NumberStyle.Point : numbers);

    /// <summary>Die Regel gibt eine echte Zahl unverändert weiter.</summary>
    private static bool IsNumber(ValueRule rule, LayeredValues values) =>
        string.IsNullOrEmpty(rule.Replacements) && (rule.Kind == ValueKind.Field ? values.IsNumber(rule.Source) : rule.Kind == ValueKind.Text && rule.Source.Trim() is ['{', .. var name, '}'] && values.IsNumber(name.Trim()));

    /// <summary>Trifft die Bedingungen eines Schritts.</summary>
    public bool Matches(PrintStep step, LayeredValues values) =>
        step.Conditions.Count == 0 || (step.AnyCondition ? step.Conditions.Any(c => Matches(c, values)) : step.Conditions.All(c => Matches(c, values)));

    /// <summary>Kürzt, ohne ein Zeichen aus zwei Einheiten zu zerschneiden.</summary>
    public static string Cut(string value, int max) => value.Length <= max ? value : value[..(max > 0 && char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];

    private bool Matches(FieldCondition condition, LayeredValues values)
    {
        // Ein fehlendes Feld ist leer: So lässt sich auch nach Angaben unterscheiden, die nicht jede Eingabe hat.
        var value = values.TryGetValue(condition.Field, out var found) ? found.Trim() : "";
        var wanted = condition.Value.Trim();
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        return condition.Operator switch
        {
            ConditionOperator.Equals => Same(value, wanted),
            ConditionOperator.NotEquals => !Same(value, wanted),
            ConditionOperator.OneOf => wanted.Split(';', StringSplitOptions.TrimEntries).Any(w => Same(value, w)),
            ConditionOperator.Contains => value.Contains(wanted, ignoreCase),
            ConditionOperator.StartsWith => value.StartsWith(wanted, ignoreCase),
            ConditionOperator.EndsWith => value.EndsWith(wanted, ignoreCase),
            ConditionOperator.Greater => Compare(condition.Field, value, wanted, values) > 0,
            ConditionOperator.Less => value.Length > 0 && Compare(condition.Field, value, wanted, values) < 0,
            ConditionOperator.Empty => value.Length == 0,
            _ => value.Length > 0,
        };
        static bool Same(string a, string b) => a.Equals(b, ignoreCase);
    }

    private int Compare(string field, string value, string wanted, LayeredValues values)
    {
        var a = Numbers.Read(value, values.IsNumber(field) ? NumberStyle.Point : numbers, out var x);
        // Den Vergleichswert schreibt ein Mensch, nicht die Quelle: Erst wenn er zweideutig ist, gilt auch für ihn, was für die Daten eingestellt ist.
        var b = Numbers.Read(wanted, NumberStyle.Auto, out var y);
        if (b == NumberText.Ambiguous) b = Numbers.Read(wanted, numbers, out y);
        if (a == NumberText.None || b == NumberText.None) return string.Compare(value, wanted, StringComparison.OrdinalIgnoreCase);
        if (a == NumberText.Ambiguous || b == NumberText.Ambiguous) throw AutomationErrors.NumberAmbiguous.With(("field", field), ("value", a == NumberText.Ambiguous ? value : wanted));
        return x.CompareTo(y);
    }

    private string Compute(string formula, LayeredValues values)
    {
        if (!_formulas.TryGetValue(formula, out var parsed)) _formulas[formula] = parsed = FieldFormula.Parse(formula);
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        try
        {
            return parsed.Compute(formula, values, now, ct);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    private async ValueTask<string> ReplaceAsync(string table, string value)
    {
        if (replacements is null) return value;
        if (_replaced.TryGetValue((table, value), out var known)) return known;
        var result = await replacements.ApplyAsync(table, value, ct);
        if (_replaced.Count < 100_000) _replaced[(table, value)] = result;
        return result;
    }
}

/// <summary>Was ein Text als Zahl ergibt.</summary>
internal enum NumberText
{
    /// <summary>Keine Zahl.</summary>
    None,

    /// <summary>Eine Zahl.</summary>
    Number,

    /// <summary>Das Trennzeichen kann Tausender oder Nachkommastellen meinen.</summary>
    Ambiguous,
}

/// <summary>Zahlen aus fremden Daten: <c>12</c>, <c>12,00</c>, <c>12.5</c>, <c>1.234,5</c>, <c>1,234.5</c>.</summary>
internal static class Numbers
{
    /// <summary>
    /// Liest eine Zahl. Ohne Vorgabe entscheidet die Schreibweise: Kommen beide Zeichen vor, trennt das letzte die Nachkommastellen; kommt eines mehrmals
    /// vor, trennt es Tausender; ein einzelnes trennt Nachkommastellen, außer es könnte auch Tausender meinen (<c>1.000</c>): Eine falsche Menge wäre
    /// schlimmer als eine Rückfrage.
    /// </summary>
    public static NumberText Read(string? text, NumberStyle style, out decimal number)
    {
        number = 0;
        var value = text?.Trim() ?? "";
        var digits = value.TrimStart('+', '-');
        if (value.Length - digits.Length > 1) return NumberText.None;
        var (comma, point) = (digits.LastIndexOf(','), digits.LastIndexOf('.'));
        var mark = style switch
        {
            NumberStyle.Comma => ',',
            NumberStyle.Point => '.',
            _ when comma >= 0 && point >= 0 => comma > point ? ',' : '.',
            _ when comma < 0 && point < 0 => '.',
            _ => Single(digits, comma >= 0 ? ',' : '.'),
        };
        if (mark == '?') return NumberText.Ambiguous;
        var parts = digits.Split(mark);
        if (parts.Length > 2 || (parts.Length == 2 && !IsDigits(parts[1]))) return NumberText.None;
        var groups = parts[0].Split(mark == ',' ? '.' : ',');
        if (!groups.All(IsDigits) || (groups.Length > 1 && (groups[0].Length > 3 || groups[0][0] == '0' || groups.Skip(1).Any(g => g.Length != 3)))) return NumberText.None;
        return decimal.TryParse($"{(value.StartsWith('-') ? "-" : "")}{string.Concat(groups)}.{(parts.Length == 2 ? parts[1] : "0")}", NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number) ? NumberText.Number : NumberText.None;
    }

    /// <summary>Dezimalzeichen, wenn nur eine Art Trennzeichen vorkommt; <c>?</c>, wenn beides gemeint sein kann.</summary>
    private static char Single(string digits, char found)
    {
        var parts = digits.Split(found);
        if (parts.Length > 2) return found == ',' ? '.' : ','; // mehrmals: Tausender
        return parts[1].Length == 3 && parts[0].Length is >= 1 and <= 3 && parts[0].Any(c => c != '0') ? '?' : found;
    }

    private static bool IsDigits(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);

    /// <summary>Ganze Zahl in Grenzen; <c>12,00</c> gilt als 12, <c>12,5</c> nicht.</summary>
    public static int Whole(string text, object field, int min, int max, NumberStyle style = NumberStyle.Auto) => Read(text, style, out var number) switch
    {
        NumberText.Ambiguous => throw AutomationErrors.NumberAmbiguous.With(("field", field), ("value", text)),
        NumberText.Number when number == decimal.Truncate(number) && number >= min && number <= max => (int)number,
        _ => throw AutomationErrors.NumberInvalid.With(("field", field), ("value", text), ("min", min), ("max", max)),
    };
}
