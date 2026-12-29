// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using Setzerei.Core;
using Setzerei.Core.Automation;

namespace Setzerei.Tests.Automation;

/// <summary>Werte, Bedingungen, Zahlen, Zeitpläne, Ordner und Nachrichten – alles, was ohne Server prüfbar ist.</summary>
public sealed class RuleTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    [Fact]
    public void Text_takes_fields_with_any_name()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Art.-Nr."] = "4711", ["order.items.sku"] = "S1" };
        Assert.Equal("A 4711/S1 {x}\t.", FieldText.Render("A {Art.-Nr.}/{ORDER.items.sku} {{x}}<HT>.", values));
        Assert.Equal(["Art.-Nr.", "b"], FieldText.Fields("{Art.-Nr.} {b} {B}"));
        Assert.True(FieldText.IsValid("a {{ b }}"));
        foreach (var wrong in new[] { "{", "}", "{}", "a {b" }) Assert.False(FieldText.IsValid(wrong), wrong);
        Assert.Equal(AutomationErrors.FieldMissing.Code, Assert.Throws<ApiException>(() => FieldText.Render("{fehlt}", values)).Code);
    }

    [Fact]
    public async Task Rules_shape_the_value()
    {
        var values = Layer(("Name", "  Größe M \u0002"), ("leer", ""), ("Preis", "1234.5"));
        Assert.Equal("GRÖSSE", (await Resolve(new ValueRule { Kind = ValueKind.Text, Source = "größe", Case = LetterCase.Upper }, values)).Replace("ß", "SS", StringComparison.Ordinal).ToUpperInvariant());
        Assert.Equal("Größe M ", await Resolve(new ValueRule { Kind = ValueKind.Field, Source = "Name", DropControl = true }, values));
        Assert.Equal("Grö", await Resolve(new ValueRule { Kind = ValueKind.Field, Source = "Name", MaxLength = 3 }, values));
        Assert.Equal("–", await Resolve(new ValueRule { Kind = ValueKind.Field, Source = "leer", WhenEmpty = "–" }, values));
        Assert.Equal("Datei a.csv", await Resolve(new ValueRule { Source = "Datei {$file}" }, values));
        Assert.Equal("a", ValueResolver.Cut("a\U0001F600", 2)); // kein halbes Zeichen
    }

    [Theory]
    [InlineData("Upper([Name])", "HOF")]
    [InlineData("[$file]", "a.csv")]
    [InlineData("[order.items.sku]", "S1")]
    [InlineData("[Art.-Nr.]", "4711")]
    [InlineData("Name & \" [Name]\"", "Hof [Name]")]
    [InlineData("Left([Art.-Nr.],2) & \"-\" & [Name]", "47-Hof")]
    public async Task Formulas_reach_every_field(string formula, string expected)
    {
        Assert.Null(FieldFormula.Parse(formula).Error);
        Assert.Equal(expected, await Resolve(new ValueRule { Kind = ValueKind.Formula, Source = formula }, Layer(("Name", "Hof"), ("order.items.sku", "S1"), ("Art.-Nr.", "4711"))));
    }

    [Fact]
    public async Task Wrong_formulas_say_why()
    {
        foreach (var wrong in new[] { "", "Upper(", "[Name", "\"offen", "Upper([Name]) )" }) Assert.NotNull(FieldFormula.Parse(wrong).Error);
        await Resolve(new ValueRule { Kind = ValueKind.Formula, Source = "[fehlt]" }, Layer(("Name", "Hof"))).Throws(AutomationErrors.FieldMissing);
        Assert.Equal(["Art.-Nr.", "Name"], FieldFormula.Parse("[Art.-Nr.] & Name & [art.-nr.]").Fields);
    }

    [Theory]
    [InlineData("a.b", ConditionOperator.Equals, "X", true)]
    [InlineData("a.b", ConditionOperator.NotEquals, "x", false)]
    [InlineData("a.b", ConditionOperator.OneOf, "y; X", true)]
    [InlineData("menge", ConditionOperator.Greater, "9", true)]
    [InlineData("menge", ConditionOperator.Less, "9", false)]
    [InlineData("fehlt", ConditionOperator.Empty, "", true)]
    [InlineData("fehlt", ConditionOperator.NotEmpty, "", false)]
    [InlineData("fehlt", ConditionOperator.Less, "9", false)]
    [InlineData("text", ConditionOperator.Contains, "WELT", true)]
    [InlineData("text", ConditionOperator.StartsWith, "hallo", true)]
    [InlineData("text", ConditionOperator.EndsWith, "hallo", false)]
    public void Conditions(string field, ConditionOperator with, string value, bool expected) =>
        Assert.Equal(expected, Resolver().Matches(new PrintStep { Conditions = [new FieldCondition(field, with, value)] }, Layer(("a.b", "x"), ("menge", "10,00"), ("text", "Hallo Welt"))));

    [Fact]
    public void All_or_any_condition()
    {
        var step = new PrintStep { Conditions = [new FieldCondition("a", ConditionOperator.Equals, "1"), new FieldCondition("b", ConditionOperator.Equals, "1")] };
        Assert.False(Resolver().Matches(step, Layer(("a", "1"), ("b", "2"))));
        Assert.True(Resolver().Matches(step with { AnyCondition = true }, Layer(("a", "1"), ("b", "2"))));
    }

    [Theory]
    [InlineData("12", 12)]
    [InlineData(" 12,00 ", 12)]
    [InlineData("1.234,0", 1234)]
    [InlineData("1,234.0", 1234)]
    [InlineData("12,5", null)]
    [InlineData("-1", null)]
    [InlineData("viele", null)]
    [InlineData("", null)]
    public void Quantities_in_foreign_notation(string text, int? expected)
    {
        if (expected is { } number) Assert.Equal(number, Numbers.Whole(text, "quantity", 0, 100_000));
        else Assert.Equal(AutomationErrors.NumberInvalid.Code, Assert.Throws<ApiException>(() => Numbers.Whole(text, "quantity", 0, 100_000)).Code);
    }

    [Theory]
    [InlineData("1.000", null, 1000, 1)]
    [InlineData("12,000", null, 12, 12000)]
    [InlineData("-1.500", null, -1500, -1.5)]
    [InlineData("1.000.000", 1000000, 1000000, "")]
    [InlineData("1,234,567.5", 1234567.5, "", 1234567.5)]
    [InlineData("1000,000", 1000, 1000, "")]
    [InlineData("0,500", 0.5, 0.5, "")]
    [InlineData("2.5", 2.5, "", 2.5)]
    [InlineData("1.23.4", "", "", "")]
    [InlineData("1.23,4", "", "", "")]
    [InlineData("1,", "", "", "")]
    [InlineData("--1", "", "", "")]
    [InlineData("1e5", "", "", "")]
    public void Separators_are_never_guessed_wrong(string text, object? auto, object? comma, object? point)
    {
        // null: zweideutig, leer: keine Zahl
        foreach (var (style, expected) in new[] { (NumberStyle.Auto, auto), (NumberStyle.Comma, comma), (NumberStyle.Point, point) })
        {
            var result = Numbers.Read(text, style, out var number);
            Assert.Equal((style, expected switch { null => NumberText.Ambiguous, "" => NumberText.None, _ => NumberText.Number }), (style, result));
            if (result == NumberText.Number) Assert.Equal(Convert.ToDecimal(expected, CultureInfo.InvariantCulture), number);
        }
    }

    [Fact]
    public async Task An_ambiguous_number_stops_quantities_and_comparisons()
    {
        Assert.Equal(AutomationErrors.NumberAmbiguous.Code, Assert.Throws<ApiException>(() => Numbers.Whole("1.000", "quantity", 0, 100_000)).Code);
        Assert.Equal(1000, Numbers.Whole("1.000", "quantity", 0, 100_000, NumberStyle.Comma));
        var step = new PrintStep { Conditions = [new FieldCondition("menge", ConditionOperator.Greater, "500")] };
        Assert.Equal(AutomationErrors.NumberAmbiguous.Code, Assert.Throws<ApiException>(() => Resolver().Matches(step, Layer(("menge", "1.000")))).Code);
        Assert.True(Resolver(NumberStyle.Comma).Matches(step, Layer(("menge", "1.000"))));
        Assert.False(Resolver(NumberStyle.Point).Matches(step, Layer(("menge", "1.000"))));
        // Eine echte Zahl in den Daten ist nie zweideutig, ein deutsch geschriebener Vergleichswert auch dort richtig.
        var record = new ValueRecord();
        record.SetNumber("menge", "1.000");
        var real = new LayeredValues(record, new Dictionary<string, string>());
        Assert.False(Resolver().Matches(step, real));
        Assert.True(Resolver().Matches(step with { Conditions = [new FieldCondition("menge", ConditionOperator.Greater, "0,5")] }, real));
        Assert.True(Resolver(NumberStyle.Point).Matches(step with { Conditions = [new FieldCondition("menge", ConditionOperator.Greater, "0,5")] }, Layer(("menge", "1.000"))));
        var text = Resolver().WholeAsync(ValueRule.From("menge"), Layer(("menge", "1.000")), "quantity", 0, 100);
        Assert.Equal(AutomationErrors.NumberAmbiguous.Code, (await Assert.ThrowsAsync<ApiException>(async () => await text)).Code);
        Assert.Equal(1, await Resolver().WholeAsync(ValueRule.From("menge"), real, "quantity", 0, 100));
        Assert.Equal(1, await Resolver().WholeAsync(new ValueRule { Source = "{menge}" }, real, "quantity", 0, 100));
    }

    [Theory]
    [InlineData("2026-05-04T10:00:00Z", "2026-05-04T16:30:00Z")] // Montag, 18:30 in Berlin
    [InlineData("2026-05-04T17:00:00Z", "2026-05-05T06:00:00Z")]
    [InlineData("2026-05-08T17:00:00Z", "2026-05-11T06:00:00Z")] // Freitagabend → Montag
    [InlineData("2026-05-04T16:30:00Z", "2026-05-05T06:00:00Z")] // genau der Termin selbst zählt nicht noch einmal
    public void Next_time_on_working_days(string after, string expected)
    {
        var schedule = new ScheduleSource { Times = ["18:30", "08:00"], Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday] };
        Assert.Equal(DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture), Schedules.Next(schedule, DateTimeOffset.Parse(after, CultureInfo.InvariantCulture), Berlin));
    }

    [Fact]
    public void Daylight_saving_neither_drops_nor_doubles_a_time()
    {
        var schedule = new ScheduleSource { Times = ["02:30"] };
        // 29. März 2026: 02:30 gibt es nicht, es wird 03:00 Sommerzeit.
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), Schedules.Next(schedule, new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero), Berlin));
        // 25. Oktober 2026: 02:30 gibt es zweimal, nur das erste zählt.
        var first = Schedules.Next(schedule, new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero), Berlin);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), first);
        Assert.Equal(new DateTimeOffset(2026, 10, 26, 1, 30, 0, TimeSpan.Zero), Schedules.Next(schedule, first!.Value, Berlin));
        Assert.Null(Schedules.Next(new ScheduleSource(), DateTimeOffset.UtcNow, Berlin));
    }

    [Fact]
    public void Folders_stay_below_their_root()
    {
        var root = Path.Combine(Path.GetTempPath(), "eingang");
        Assert.Equal(Path.Combine(root, "a", "b"), ServerFolders.Resolve([root], root, "a/b"));
        Assert.Equal(root, ServerFolders.Resolve([root], root + Path.DirectorySeparatorChar, ""));
        foreach (var wrong in new[] { "..", "../x", "a/../../x", "a//b", "C:/Windows", "/etc", "a\\..\\..", "a:b", "x. ", "." }) Assert.Equal(AutomationErrors.FolderNotAllowed.Code, Assert.Throws<ApiException>(() => ServerFolders.Resolve([root], root, wrong)).Code);
        Assert.Throws<ApiException>(() => ServerFolders.Resolve([root], root + "2", "a"));
        Assert.False(ServerFolders.IsRoot("relativ"));
        Assert.False(ServerFolders.IsRoot(Path.GetPathRoot(root)!));
        Assert.True(ServerFolders.IsRoot(root));
    }

    [Theory]
    [InlineData("*.csv", "a.CSV", true)]
    [InlineData("*.csv;*.txt", "a.txt", true)]
    [InlineData("*.*", "ohne", true)]
    [InlineData("LS_??.xml", "LS_12.xml", true)]
    [InlineData("*.csv", "a.csv.tmp", false)]
    public void File_patterns(string pattern, string name, bool expected) => Assert.Equal(expected, ServerFolders.Matches(pattern, name));

    [Theory]
    [InlineData("*.csv", "*.txt", false)]
    [InlineData("*.csv", "a*.csv", true)]
    [InlineData("*.csv;*.xml", "*.txt;*.XML", true)]
    [InlineData("*.*", "*.csv", true)]
    public void Overlapping_patterns(string a, string b, bool expected) => Assert.Equal(expected, ServerFolders.Overlap(a, b));

    [Fact]
    public void Messages_split_however_the_bytes_arrive()
    {
        var bytes = Encoding.UTF8.GetBytes("eins\r\nzwei\r\n\r\ndrei");
        for (var size = 1; size <= bytes.Length; size++)
        {
            var splitter = new MessageSplitter(new TcpSource { End = MessageEnd.Text });
            var messages = bytes.Chunk(size).SelectMany(c => splitter.Add(c)).Select(Encoding.UTF8.GetString).ToList();
            Assert.Equal(["eins", "zwei"], messages);
            Assert.Equal("drei", Encoding.UTF8.GetString(splitter.Rest()));
        }
        var fixedLength = new MessageSplitter(new TcpSource { End = MessageEnd.Length, Length = 4 });
        Assert.Equal(["eins", "zwei"], fixedLength.Add("einszweidr"u8).Select(Encoding.UTF8.GetString));
        Assert.Equal(2, fixedLength.Pending);
        var framed = new MessageSplitter(new TcpSource { End = MessageEnd.Text, EndText = "<ETX>" });
        Assert.Equal("\u0002A", Encoding.UTF8.GetString(Assert.Single(framed.Add("\u0002A\u0003"u8))));
    }

    [Fact]
    public void A_definition_with_null_is_refused()
    {
        var definition = SetzereiJson.Read<AutomationDefinition>("""{"source":null,"steps":[{"template":null,"values":{"A":null}},null]}""")!;
        var fields = Assert.Throws<ApiException>(() => DefinitionRules.RequireSane(definition)).Fields!;
        Assert.Equal(["source", "steps[0].template", "steps[0].values.A", "steps[1]"], fields.Keys.Order(StringComparer.Ordinal));
        DefinitionRules.RequireSane(new AutomationDefinition());
    }

    private static LayeredValues Layer(params (string Name, string Value)[] values) => new(values.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["$file"] = "a.csv" });

    private static async Task<string> Resolve(ValueRule rule, LayeredValues values) => await Resolver().ResolveAsync(rule, values);

    private static ValueResolver Resolver(NumberStyle numbers = NumberStyle.Auto) => new(null, CultureInfo.GetCultureInfo("de-DE"), DateTimeOffset.UtcNow, numbers, default);
}
