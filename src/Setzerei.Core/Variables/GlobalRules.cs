// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Numerics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core.Library;

namespace Setzerei.Core.Variables;

/// <summary>
/// Rechnet Zähler weiter, die kein Etikett druckt (Nummern ziehen, Demo), und sagt, wann einer zu Ende ist. Gezählt wird immer mit der
/// Daten-Engine von Plakette. Nach der letzten Nummer steht der Zähler auf ihr, mit <see cref="Used"/> als Stand der Wiederholung.
/// </summary>
public static class GlobalCounters
{
    /// <summary>
    /// <see cref="GlobalVariable.RepeatState"/> eines Zählers, dessen Wert verbraucht ist und auf den keiner folgt. So steht es auch in der
    /// Datei von Plakette (seit 1.7).
    /// </summary>
    internal const int Used = -1;

    /// <summary>Merker, mit dem ältere Ausfuhren der Setzerei dasselbe sagen.</summary>
    internal const string ExhaustedKey = "exhausted";

    /// <summary>
    /// Stände nach <paramref name="count"/> Etiketten für <see cref="IGlobalVariables.ReserveAsync"/>. Variablen ohne Zähler bleiben, wie sie sind.
    /// Wirft SET-6003, wenn ein Zähler nicht mehr so viele Nummern hat; dann wird nichts reserviert.
    /// </summary>
    /// <param name="before">Stände vor dem Auftrag.</param>
    /// <param name="count">Anzahl der Etiketten, die denselben Zähler weiterschalten (Menge ohne Kopien).</param>
    /// <param name="jobTime">Zeitpunkt des Auftrags in der Zeitzone des Servers; bestimmt das Zurücksetzen mit Datum und Uhrzeit.</param>
    public static IReadOnlyDictionary<string, GlobalVariable> Advance(IReadOnlyDictionary<string, GlobalVariable> before, int count, DateTimeOffset jobTime)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var after = new Dictionary<string, GlobalVariable>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, variable) in before)
        {
            after[name] = variable.Kind == GlobalVariableKind.Counter && count > 0 ? Next(variable, count, jobTime) : variable;
        }
        return after;
    }

    /// <summary>Alle Nummern des Zählers sind vergeben.</summary>
    public static bool IsExhausted(GlobalVariable variable) => variable.RepeatState < 0;

    internal static GlobalVariable WithExhausted(GlobalVariable variable, bool exhausted)
    {
        if (exhausted) variable.RepeatState = Used;
        else if (variable.RepeatState < 0) variable.RepeatState = 0;
        return variable;
    }

    /// <summary>Daten-Engine von Plakette mit nichts als dieser einen Variablen. Sie steht auf dem Etikett, denn nur dort zählt ein Zähler.</summary>
    internal static LabelDataEngine Engine(GlobalVariable variable, DateTimeOffset time)
    {
        var document = new LabelDocument { Variables = [new GlobalVariableReference { Name = "v", GlobalName = variable.Name }], Items = { new TextItem { Content = "{v}" } } };
        var globals = new Dictionary<string, GlobalVariable>(StringComparer.OrdinalIgnoreCase) { [variable.Name] = variable };
        return new LabelDataEngine(document, new Dictionary<string, string>(), new Dictionary<string, long>(), new FixedClock(time),
            new DataContext { Globals = globals, Culture = CultureInfo.InvariantCulture });
    }

    /// <summary>Ausgabe für das Etikett mit der Nummer <paramref name="index"/> ab dem jetzigen Stand; <c>null</c> jenseits der letzten Nummer.</summary>
    internal static string? Output(LabelDataEngine engine, int index) => engine.Preview("v", index, out _);

    /// <summary>
    /// Stand mit der nächsten freien Nummer. Ein verbrauchter Zähler geht hinter seiner letzten weiter, wenn neue Grenzen, der Überlauf oder
    /// Datum und Uhrzeit ihm wieder Nummern geben; sonst bleibt er verbraucht.
    /// </summary>
    internal static GlobalVariable Settle(GlobalVariable variable, DateTimeOffset time)
    {
        if (variable.Kind != GlobalVariableKind.Counter || !IsExhausted(variable)) return variable;
        if (!Engine(variable, time).Finish(0).Globals.TryGetValue(variable.Name, out var next)) return variable;
        next.LastTime = variable.LastTime;
        return next;
    }

    private static GlobalVariable Next(GlobalVariable variable, int count, DateTimeOffset jobTime)
    {
        var engine = Engine(variable, jobTime);
        if (IsExhausted(variable) && Output(engine, 0) is null) throw VariablesErrors.CounterExhausted.With(("name", variable.Name));
        if (Output(engine, count - 1) is null) throw VariablesErrors.CounterTooShort.With(("name", variable.Name), ("count", count));
        return engine.Finish(count).Globals[variable.Name];
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset Now => now;
    }
}

/// <summary>Regeln und Dateiform globaler Variablen.</summary>
internal static class GlobalRules
{
    public const int MaxRepeat = 1_000_000;
    public const long MaxStep = 1_000_000_000_000;

    /// <summary>Dateiform von Plakette (<c>global-variables.json</c>): camelCase, leere Felder fehlen, Kommentare erlaubt.</summary>
    public static JsonSerializerOptions File { get; } = Options(indented: true);

    private static readonly JsonSerializerOptions Column = Options(indented: false);

    private static JsonSerializerOptions Options(bool indented)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = indented,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            MaxDepth = 32,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary>Regeln ohne Kennung, Namen, Beschreibung und Stand, für die Spalte <c>rules</c>. Felder neuerer Fassungen von Plakette bleiben erhalten.</summary>
    public static string WriteRules(GlobalVariable variable)
    {
        var rules = variable.Clone();
        (rules.Id, rules.Name, rules.Description, rules.Value, rules.RepeatState, rules.LastTime) = ("", "", "", "", 0, null);
        return JsonSerializer.Serialize(rules, Column);
    }

    /// <summary>Gegenstück zu <see cref="WriteRules"/>.</summary>
    public static GlobalVariable ReadRules(string rules) => JsonSerializer.Deserialize<GlobalVariable>(rules, Column)!;

    /// <summary>Startwert nach einem Neubeginn, wie die Daten-Engine ihn bildet.</summary>
    public static string Restart(GlobalVariable variable) =>
        variable.ResetValue ?? variable.Minimum ?? (variable.Mode == CounterMode.CharacterSet && Alphabet(variable) is { Length: > 0 } alphabet ? alphabet[0].ToString() : "1");

    /// <summary>
    /// Bringt eine Variable in die gespeicherte Form: leere Grenzen fehlen, Werte ohne Leerraum am Rand, Angaben, die zur Art nicht passen, auf Vorgabe.
    /// </summary>
    public static void Normalize(GlobalVariable variable)
    {
        variable.Name = variable.Name?.Trim() ?? "";
        variable.Description = variable.Description?.Trim() ?? "";
        variable.Value ??= "";
        if (variable.Extra?.Remove(GlobalCounters.ExhaustedKey, out var spent) == true)
        {
            if (spent.ValueKind == JsonValueKind.True) variable.RepeatState = GlobalCounters.Used;
            if (variable.Extra.Count == 0) variable.Extra = null;
        }
        variable.Prefix = Empty(variable.Prefix);
        variable.Suffix = Empty(variable.Suffix);
        variable.Minimum = Blank(variable.Minimum);
        variable.Maximum = Blank(variable.Maximum);
        variable.ResetValue = Blank(variable.ResetValue);
        if (string.IsNullOrEmpty(variable.PadCharacter)) variable.PadCharacter = " ";
        if (variable.Allowed != AllowedCharacters.Custom) variable.CustomCharacters = null;
        if (variable.Kind == GlobalVariableKind.Value)
        {
            (variable.Mode, variable.Step, variable.RepeatEach, variable.RepeatState, variable.RolloverAtLimits, variable.ResetValue, variable.DateReset, variable.LastTime)
                = (CounterMode.Numeric, 1, 1, 0, false, null, null, null);
            return;
        }
        if (variable.Mode != CounterMode.CharacterSet) (variable.Allowed, variable.CustomCharacters) = (AllowedCharacters.Any, null);
        variable.Value = variable.Value.Trim();
        if (variable.Value.Length == 0) variable.Value = Restart(variable);
        // Hatten schon alle Etiketten den Wert, ist er verbraucht: Mit einem kleineren Stand käme die Nummer noch einmal.
        if (variable.RepeatState < 0 || variable.RepeatState >= Math.Max(1, variable.RepeatEach)) variable.RepeatState = GlobalCounters.Used;
        if (variable.DateReset is { } reset)
        {
            if (reset.Kind is not (CounterResetKind.DayOfMonth or CounterResetKind.Weekday)) reset.Day = null;
            else if (reset.Kind == CounterResetKind.DayOfMonth) reset.Day ??= 1;
            reset.Time = reset.Kind == CounterResetKind.TimeOfDay ? Blank(reset.Time) ?? "00:00" : null;
        }
    }

    /// <summary>Prüft alle Angaben außer der Eindeutigkeit des Namens.</summary>
    public static void Check(GlobalVariable variable, Validation validation)
    {
        if (variable.Name.Length == 0) validation.Add("name", "common.required");
        else if (!Variable.IsValidName(variable.Name)) validation.Add("name", "variables.nameInvalid", ("max", Variable.MaxNameLength));
        validation.Text("description", variable.Description, 1000, multiline: true);
        Line(validation, "prefix", variable.Prefix, 200);
        Line(validation, "suffix", variable.Suffix, 200);
        Line(validation, "minimum", variable.Minimum, 200);
        Line(validation, "maximum", variable.Maximum, 200);
        Line(validation, "resetValue", variable.ResetValue, 200);
        if (variable.Allowed == AllowedCharacters.Custom)
        {
            if (string.IsNullOrEmpty(variable.CustomCharacters)) validation.Add("customCharacters", "common.required");
            else Line(validation, "customCharacters", variable.CustomCharacters, 500);
        }
        if (variable.Length is { } length && (length < 1 || length > LongestValue(variable))) validation.Add("length", "common.outOfRange", ("min", 1), ("max", LongestValue(variable)));
        else if (variable.Length is null && (variable.FixedLength || variable.Padding != PaddingMode.None)) validation.Add("length", "common.required");
        if (variable.PadCharacter.Length != 1 || char.IsControl(variable.PadCharacter[0])) validation.Add("padCharacter", "variables.padCharacterInvalid");
        if (variable.Kind == GlobalVariableKind.Counter) CheckCounter(variable, validation);
        if (!validation.Ok) return;

        foreach (var (field, text) in new[] { ("minimum", variable.Minimum), ("maximum", variable.Maximum), ("resetValue", variable.ResetValue) })
        {
            if (text?.Length > LongestValue(variable)) validation.Add(field, "common.tooLong", ("max", LongestValue(variable)));
            else if (text is not null && variable.Kind == GlobalVariableKind.Counter && !Countable(variable, text)) validation.Add(field, NotCountableKey(variable));
        }
        if (!validation.Ok) return;
        if (variable is { Minimum: not null, Maximum: not null } && Compare(variable, variable.Minimum, variable.Maximum) is > 0) validation.Add("maximum", "variables.maximumBelowMinimum");
        else if (variable.ResetValue is { } reset) CheckRange(variable, "resetValue", reset, validation);
        if (!validation.Ok) return;
        CheckValue(variable, "value", variable.Value, validation);
    }

    /// <summary>Zähler über Buchstaben rechnen mit allen Stellen, siehe <see cref="TemplateLimits.MaxCounterLength"/>.</summary>
    private static int LongestValue(GlobalVariable variable) =>
        variable is { Kind: GlobalVariableKind.Counter, Mode: not CounterMode.Numeric } ? TemplateLimits.MaxCounterLength : Variable.MaxLengthLimit;

    /// <summary>Der Wert passt zu den Regeln.</summary>
    public static bool Fits(GlobalVariable variable, string value)
    {
        var validation = new Validation();
        CheckValue(variable, "value", value, validation);
        return validation.Ok;
    }

    /// <summary>Prüft einen Wert gegen die Regeln der Variablen.</summary>
    public static void CheckValue(GlobalVariable variable, string field, string value, Validation validation)
    {
        if (value.Length > LongestValue(variable))
        {
            validation.Add(field, "common.tooLong", ("max", LongestValue(variable)));
            return;
        }
        if (variable.Kind == GlobalVariableKind.Counter)
        {
            if (!Countable(variable, value)) validation.Add(field, NotCountableKey(variable));
            else if (variable is { FixedLength: true, Length: { } width } && value.TrimStart('-').Length > width) validation.Add(field, "common.tooLong", ("max", width));
            else CheckRange(variable, field, value, validation);
            return;
        }
        if (value.Length == 0) return; // „noch kein Wert“ ist erlaubt
        if (!CharacterSets.IsValid(value, variable.Allowed, variable.CustomCharacters)) validation.Add(field, "variables.charactersInvalid");
        else if (variable.Length is { } max && CharacterSets.Length(value) > max) validation.Add(field, "common.tooLong", ("max", max));
        else if (variable is { FixedLength: true, Padding: PaddingMode.None, Length: { } exact } && CharacterSets.Length(value) != exact) validation.Add(field, "variables.lengthNotExact", ("length", exact));
        else CheckRange(variable, field, value, validation);
    }

    /// <summary>Wie viele verschiedene Nummern der Zähler vom jetzigen Stand an noch hat; <c>null</c> = unbegrenzt oder nicht bestimmbar.</summary>
    public static long? Remaining(GlobalVariable variable)
    {
        if (variable.Kind != GlobalVariableKind.Counter || variable.RolloverAtLimits || variable.Step == 0) return null;
        if (GlobalCounters.IsExhausted(variable)) return 0;
        var limit = variable.Step > 0 ? variable.Maximum : variable.Minimum;
        if (limit is null || Number(variable, variable.Value) is not { } now || Number(variable, limit) is not { } end) return null;
        var steps = BigInteger.Abs(end - now) / BigInteger.Abs(variable.Step) + 1;
        return steps > long.MaxValue ? null : (long)steps;
    }

    private static void CheckCounter(GlobalVariable variable, Validation validation)
    {
        if (variable.Step == 0 || variable.Step is > MaxStep or < -MaxStep) validation.Add("step", "variables.stepInvalid", ("max", MaxStep));
        validation.Range("repeatEach", variable.RepeatEach, 1, MaxRepeat);
        if (variable.Mode == CounterMode.CharacterSet && Alphabet(variable) is not { Length: >= 2 })
        {
            validation.Add(variable.Allowed == AllowedCharacters.Custom ? "customCharacters" : "allowed", "variables.alphabetMissing");
        }
        if (variable.RolloverAtLimits && !variable.FixedLength && (variable.Step > 0 ? variable.Maximum : variable.Minimum) is null)
        {
            validation.Add(variable.Step > 0 ? "maximum" : "minimum", "variables.rolloverWithoutLimit");
        }
        if (variable.DateReset is not { } reset) return;
        if (reset.Day is { } day)
        {
            var max = reset.Kind == CounterResetKind.Weekday ? 7 : 31;
            if (day < 1 || day > max) validation.Add("dateReset.day", "common.outOfRange", ("min", 1), ("max", max));
        }
        if (reset.Time is { } time && !TimeOnly.TryParseExact(time, ["HH:mm:ss", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) validation.Add("dateReset.time", "variables.timeInvalid");
    }

    private static void CheckRange(GlobalVariable variable, string field, string value, Validation validation)
    {
        if (variable.Minimum is { } min && Compare(variable, value, min) is < 0) validation.Add(field, "variables.belowMinimum", ("min", min));
        if (variable.Maximum is { } max && Compare(variable, value, max) is > 0) validation.Add(field, "variables.aboveMaximum", ("max", max));
    }

    private static string? Alphabet(GlobalVariable variable) => CharacterSets.Alphabet(variable.Allowed, variable.CustomCharacters);

    private static string NotCountableKey(GlobalVariable variable) => variable.Mode == CounterMode.Numeric ? "variables.notANumber" : "variables.notCountable";

    private static bool Countable(GlobalVariable variable, string text) => Number(variable, text) is not null;

    private static BigInteger? Number(GlobalVariable variable, string text)
    {
        if (variable.Mode == CounterMode.Numeric) return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;
        return CounterArithmetic.ToNumber(text, variable.Mode, variable.Mode == CounterMode.CharacterSet ? Alphabet(variable) : null);
    }

    private static int? Compare(GlobalVariable variable, string left, string right) => variable.Kind == GlobalVariableKind.Counter
        ? Number(variable, left) is { } a && Number(variable, right) is { } b ? a.CompareTo(b) : null
        : VariableRules.CompareNumberOrText(left, right, CultureInfo.InvariantCulture);

    private static void Line(Validation validation, string field, string? text, int max)
    {
        if (text?.Length > max) validation.Add(field, "common.tooLong", ("max", max));
        else if (text?.Any(c => c is '\0' or '\r' or '\n') == true) validation.Add(field, "common.controlCharacters");
    }

    private static string? Empty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
