// SPDX-License-Identifier: MIT
using System.Text;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Plakette.Core.Data;

namespace Setzerei.Tests.Automation;

/// <summary>Lesen der Formate und Vorschläge aus Beispielen.</summary>
public sealed class InputReaderTests
{
    [Fact]
    public void Csv_with_header_quotes_and_short_lines()
    {
        var data = Read(new FormatDefinition(), "Nr;Text;Menge\r\n1;\"Schraube; M4\";5\r\n2;Mutter\r\n");
        Assert.Equal(["Nr", "Text", "Menge"], data.Fields);
        Assert.Equal(["1|Schraube; M4|5", "2|Mutter|"], Rows(data));
        Assert.Equal("5", data.Records[0]["menge"]); // ohne Rücksicht auf Groß- und Kleinschreibung
    }

    [Fact]
    public void Csv_without_header_uses_the_given_names()
    {
        var data = Read(new FormatDefinition { HeaderRow = false, Delimiter = "\\t", Columns = [new ColumnDefinition("Artikel"), new ColumnDefinition("Menge")] }, "4711\t2\n4712\t1\n");
        Assert.Equal(["Artikel", "Menge"], data.Fields);
        Assert.Equal(["4711|2", "4712|1"], Rows(data));
    }

    [Fact]
    public void Umlauts_of_old_programs_arrive()
    {
        CodePagesEncodingProvider.Instance.GetEncoding(1252);
        var data = InputReader.Read(new FormatDefinition(), CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes("Ort\nKöln\n"), null, default);
        Assert.Equal("Köln", data.Records[0]["Ort"]);
        Assert.Equal("Köln", InputReader.Read(new FormatDefinition(), [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Ort\nKöln\n")], null, default).Records[0]["Ort"]);
    }

    [Fact]
    public void Fixed_width_columns()
    {
        var data = Read(new FormatDefinition { Kind = InputFormat.Fixed, Columns = [new ColumnDefinition("Artikel", 1, 6), new ColumnDefinition("Menge", 7, 3)] }, "4711    2\n4712   10\n");
        Assert.Equal(["4711|2", "4712|10"], [.. data.Records.Select(r => $"{r["Artikel"].Trim()}|{r["Menge"].Trim()}")]);
    }

    [Fact]
    public void Json_list_gives_one_record_per_entry_with_the_fields_above()
    {
        const string text = """{"order":{"id":"A1","customer":{"name":"Hof"},"items":[{"sku":"1","tags":["x","y"]},{"sku":"2","note":null}]}}""";
        var data = Read(new FormatDefinition { Kind = InputFormat.Json, RecordPath = "order.items" }, text);
        Assert.Equal(2, data.Records.Count);
        Assert.Equal(("A1", "Hof", "1", "y"), (data.Records[0]["order.id"], data.Records[0]["order.customer.name"], data.Records[0]["order.items.sku"], data.Records[0]["order.items.tags.2"]));
        Assert.Equal("", data.Records[1]["order.items.note"]);
        Assert.Equal(["order.items"], InputReader.RecordPaths(new FormatDefinition { Kind = InputFormat.Json }, Encoding.UTF8.GetBytes(text), default));
        Assert.Single(Read(new FormatDefinition { Kind = InputFormat.Json }, text).Records);
        Assert.Equal(2, Read(new FormatDefinition { Kind = InputFormat.Json }, """[{"a":1},{"a":2}]""").Records.Count);
    }

    [Fact]
    public void Real_numbers_in_json_are_told_from_text()
    {
        var data = InputReader.Read(new FormatDefinition { Kind = InputFormat.Json, RecordPath = "zeilen" }, """{"faktor":1.250,"zeilen":[{"menge":1.000,"text":"1.000"}]}"""u8.ToArray(), null, default);
        var record = Assert.IsType<ValueRecord>(Assert.Single(data.Records));
        Assert.Equal(("1.000", "1.000", "1.250"), (record["zeilen.menge"], record["zeilen.text"], record["faktor"]));
        Assert.Equal((true, false, true), (record.IsNumber("zeilen.menge"), record.IsNumber("zeilen.text"), record.IsNumber("faktor")));
    }

    [Fact]
    public void Xml_list_with_attributes_and_namespaces()
    {
        const string text = """<o:Order xmlns:o="urn:x" no="A1"><Customer>Hof</Customer><Items><Item sku="1"><Qty>2</Qty></Item><Item sku="2"><Qty>3</Qty></Item></Items></o:Order>""";
        var data = Read(new FormatDefinition { Kind = InputFormat.Xml, RecordPath = "Items.Item" }, text);
        Assert.Equal(["A1|Hof|1|2", "A1|Hof|2|3"], [.. data.Records.Select(r => $"{r["@no"]}|{r["Customer"]}|{r["Items.Item.@sku"]}|{r["Items.Item.Qty"]}")]);
        Assert.Equal(["Items.Item"], InputReader.RecordPaths(new FormatDefinition { Kind = InputFormat.Xml }, Encoding.UTF8.GetBytes(text), default));
    }

    [Theory]
    [InlineData("<!DOCTYPE a [<!ENTITY x SYSTEM \"file:///c:/windows/win.ini\">]><a>&x;</a>")]
    [InlineData("<!DOCTYPE a [<!ENTITY x \"aaaaaaaaaa\"><!ENTITY y \"&x;&x;&x;&x;\">]><a>&y;</a>")]
    [InlineData("<a><b></a>")]
    public void Dangerous_or_broken_xml_is_refused(string text) => Assert.Equal(AutomationErrors.InputUnreadable.Code, Assert.Throws<ApiException>(() => Read(new FormatDefinition { Kind = InputFormat.Xml }, text)).Code);

    [Fact]
    public void Free_text_with_positions_marks_and_patterns()
    {
        var format = new FormatDefinition
        {
            Kind = InputFormat.Text, Split = TextSplit.StartsWith, SplitText = "LIEFERUNG", Fields =
            [
                new TextField { Name = "Nummer", Find = TextFind.Between, After = "LIEFERUNG ", Before = " vom" }, new TextField { Name = "Ort", Find = TextFind.Position, Line = 2, From = 6 },
                new TextField { Name = "Gewicht", Find = TextFind.Pattern, Pattern = @"(\d+,\d) kg", Required = false },
            ],
        };
        var data = Read(format, "Kopfzeile\nLIEFERUNG 88 vom 3.5.\nOrt: Köln\n12,5 kg\nLIEFERUNG 89 vom 4.5.\nOrt: Bonn\n");
        Assert.Equal(["88|Köln|12,5", "89|Bonn|"], Rows(data));

        var missing = Assert.Throws<ApiException>(() => Read(format with { Split = TextSplit.Lines }, "LIEFERUNG 88 vom\n"));
        Assert.Equal((AutomationErrors.FieldMissing.Code, "Ort"), (missing.Code, missing.Args["field"]));
    }

    [Fact]
    public void A_pattern_that_never_ends_is_stopped()
    {
        var format = new FormatDefinition { Kind = InputFormat.Text, Fields = [new TextField { Name = "X", Find = TextFind.Pattern, Pattern = "^(a+)+$" }] };
        Assert.Equal(AutomationErrors.TooSlow.Code, Assert.Throws<ApiException>(() => Read(format, new string('a', 60) + "!")).Code);
    }

    [Fact]
    public void Print_commands_are_read_as_data()
    {
        var data = Read(new FormatDefinition { Kind = InputFormat.PrintData }, "^XA^FO20,20^A0N,30^FDArtikel 4711^FS^FO20,60^BCN,80^FD340012^FS^XZ^XA^FO20,20^A0N,30^FDArtikel 4712^FS^XZ");
        Assert.Equal(2, data.Records.Count);
        Assert.Equal("Artikel 4711", data.Records[0]["F1"]);
        Assert.Equal("340012", data.Records[0]["F2"]);
        Assert.Equal("Artikel 4712", data.Records[1]["F1"]);
    }

    [Fact]
    public void Form_data_and_empty_input()
    {
        Assert.Equal("Köln & Bonn", Read(new FormatDefinition { Kind = InputFormat.Form }, "Ort=K%C3%B6ln+%26+Bonn&Menge=2").Records[0]["Ort"]);
        Assert.Single(Read(new FormatDefinition { Kind = InputFormat.None }, "egal").Records);
        Assert.Empty(Read(new FormatDefinition(), "").Records);
    }

    [Theory]
    [InlineData("Nr;Name;Menge\n1;Schraube;2\n2;Mutter;3\n", "a.csv", InputFormat.Csv, ";")]
    [InlineData("Nr\tName\n1\tSchraube\n2\tMutter\n", "a.txt", InputFormat.Csv, "\\t")]
    [InlineData("""{"items":[{"sku":"1"},{"sku":"2"}]}""", null, InputFormat.Json, null)]
    [InlineData("<a><b><c>1</c></b><b><c>2</c></b></a>", null, InputFormat.Xml, null)]
    [InlineData("^XA^FO20,20^A0N,30^FDArtikel^FS^XZ", null, InputFormat.PrintData, null)]
    [InlineData("LIEFERUNG 88 vom 3.5.", null, InputFormat.Text, null)]
    [InlineData("  \r\n", null, InputFormat.None, null)]
    public void Suggestions_fit_the_sample(string text, string? name, InputFormat kind, string? delimiter)
    {
        var format = InputReader.Suggest(Encoding.UTF8.GetBytes(text), name, default);
        Assert.Equal(kind, format.Kind);
        if (delimiter is not null) Assert.Equal((delimiter, true), (format.Delimiter, format.HeaderRow));
        if (kind is InputFormat.Json) Assert.Equal("items", format.RecordPath);
        if (kind is InputFormat.Xml) Assert.Equal("b", format.RecordPath);
        Assert.NotNull(InputReader.Read(format, Encoding.UTF8.GetBytes(text), name, default));
    }

    [Fact]
    public void A_preview_reads_only_the_first_records()
    {
        var text = "Nr\n" + string.Join('\n', Enumerable.Range(1, 5000));
        Assert.Equal(10, InputReader.Read(new FormatDefinition(), Encoding.UTF8.GetBytes(text), null, default, 10).Records.Count);
        Assert.Equal(5000, Read(new FormatDefinition(), text).Records.Count);
    }

    [Fact]
    public void Too_many_records_are_refused() =>
        Assert.Equal(AutomationErrors.TooManyRecords.Code, Assert.Throws<ApiException>(() => Read(new FormatDefinition(), "Nr\n" + string.Join('\n', Enumerable.Range(1, InputReader.MaxRecords + 1)))).Code);

    [Theory]
    [InlineData(InputFormat.Csv)]
    [InlineData(InputFormat.Fixed)]
    public void Many_columns_and_short_rows_need_little_memory(InputFormat kind)
    {
        var columns = Enumerable.Range(1, 2000).Select(i => new ColumnDefinition($"S{i}", i, 1)).ToList();
        var format = new FormatDefinition { Kind = kind, Columns = columns };
        string Text(int rows) => (kind == InputFormat.Csv ? string.Join(';', columns.Select(c => c.Name)) + "\n" : "") + string.Concat(Enumerable.Repeat("x\n", rows));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var data = Read(format, Text(2400));
        // Feste Breite zerlegt jede Zeile in alle Spalten; das bleibt durch die Höchstzahl der Werte begrenzt.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, kind == InputFormat.Csv ? 10_000_000 : 100_000_000);
        Assert.Equal((2400, "x", "", 2000), (data.Records.Count, data.Records[7]["s1"], data.Records[7]["S2000"], data.Records[7].Count));
        Assert.False(data.Records[7].TryGetValue("S2001", out _));

        foreach (var rows in new[] { 5000, 100_000 })
        {
            before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(AutomationErrors.TooManyValues.Code, Assert.Throws<ApiException>(() => Read(format, Text(rows))).Code);
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 20_000_000);
        }
        Assert.Equal(AutomationErrors.TooManyValues.Code, Assert.Throws<ApiException>(() => Read(new FormatDefinition(), string.Join(';', Enumerable.Range(1, 2001)))).Code);
        Assert.Equal(AutomationErrors.TooManyValues.Code, Assert.Throws<ApiException>(() => Read(new FormatDefinition(), string.Concat(Enumerable.Repeat(new string(';', 1999) + "\n", 2600)))).Code);
    }

    [Fact]
    public void Deep_xml_is_refused_before_a_tree_is_built()
    {
        static byte[] Nested(int depth) => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<a>", depth)) + "x" + string.Concat(Enumerable.Repeat("</a>", depth)));
        var format = new FormatDefinition { Kind = InputFormat.Xml };
        Assert.Single(InputReader.Read(format, Nested(64), null, default).Records);
        Assert.Equal(AutomationErrors.InputUnreadable.Code, Assert.Throws<ApiException>(() => InputReader.Read(format, Nested(66), null, default)).Code);
        // Der Aufwand wuchs mit dem Quadrat der Tiefe: Für eine Datei dieser Größe rechnete der Server viele Minuten.
        var deep = Nested(200_000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<ApiException>(() => InputReader.Read(format, deep, null, default));
        Assert.NotEqual(InputFormat.Xml, InputReader.Suggest(deep, null, default).Kind);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 5);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => InputReader.Read(format, Nested(3), null, stop.Token));
    }

    [Fact]
    public void Broken_input_never_escapes_as_an_unexpected_error()
    {
        var random = new Random(7);
        foreach (var kind in Enum.GetValues<InputFormat>())
        {
            for (var i = 0; i < 150; i++)
            {
                var bytes = new byte[random.Next(200)];
                random.NextBytes(bytes);
                if (i % 3 == 0) for (var j = 0; j < bytes.Length; j++) bytes[j] = (byte)"{}[]<>/^XA;,\"\n=&"[bytes[j] % 16];
                try
                {
                    InputReader.Suggest(bytes, null, default);
                    InputReader.RecordPaths(new FormatDefinition { Kind = kind }, bytes, default);
                    InputReader.Read(new FormatDefinition { Kind = kind, Fields = [new TextField { Name = "F", After = "X" }], Columns = [new ColumnDefinition("A", 1, 3)] }, bytes, "x.txt", default);
                }
                catch (ApiException)
                {
                    // eine verständliche Absage ist in Ordnung
                }
            }
        }
    }

    private static InputData Read(FormatDefinition format, string text) => InputReader.Read(format, Encoding.UTF8.GetBytes(text), null, default);

    private static IReadOnlyList<string> Rows(InputData data) => [.. data.Records.Select(r => string.Join('|', data.Fields.Select(f => r[f])))];
}
