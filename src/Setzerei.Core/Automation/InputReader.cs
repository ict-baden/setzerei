// SPDX-License-Identifier: MIT
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Extensibility;
using Plakette.Core.Import.Dpl;
using Plakette.Core.Import.Epl2;
using Plakette.Core.Import.Cpcl;
using Plakette.Core.Import.Jscript;
using Plakette.Core.Import.Sbpl;
using Plakette.Core.Import.Tspl;
using Plakette.Core.Import.Zpl;
using Plakette.Core.Model;
using Plakette.Core.Production;

namespace Setzerei.Core.Automation;

/// <summary>Gelesene Eingabe: Datensätze mit benannten Feldern.</summary>
/// <param name="Fields">Alle vorkommenden Felder in der Reihenfolge ihres ersten Auftretens.</param>
/// <param name="Records">Datensätze; Feldnamen ohne Rücksicht auf Groß-/Kleinschreibung.</param>
internal sealed record InputData(IReadOnlyList<string> Fields, IReadOnlyList<IReadOnlyDictionary<string, string>> Records);

/// <summary>Datensatz, der noch weiß, welche Werte in den Daten echte Zahlen waren und kein Text; bei ihnen ist ein Punkt immer das Dezimalzeichen.</summary>
internal sealed class ValueRecord() : Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    private HashSet<string>? _numbers;

    /// <summary>Trägt eine echte Zahl ein.</summary>
    public void SetNumber(string name, string value)
    {
        this[name] = value;
        (_numbers ??= new(StringComparer.OrdinalIgnoreCase)).Add(name);
    }

    /// <summary>Der Wert war eine echte Zahl.</summary>
    public bool IsNumber(string name) => _numbers?.Contains(name) == true;
}

/// <summary>
/// Liest eine Eingabe nach ihrer Beschreibung. Reine Rechenarbeit ohne Datei-, Netz- oder Datenbankzugriff; Fehler sagen, was nicht passt und wo.
/// Druckbefehle anderer Systeme werden nur gedeutet, nie weitergeschickt.
/// </summary>
internal static class InputReader
{
    /// <summary>Datensätze je Eingabe.</summary>
    public const int MaxRecords = 100_000;

    /// <summary>Felder je Eingabe.</summary>
    public const int MaxFields = 2000;

    private const long MaxValues = 5_000_000;

    /// <summary>Namen, die eine Auftragsdatei selbst vorgibt.</summary>
    public const string JobTemplate = "$template", JobPrinter = "$printer", JobQuantity = "$quantity", JobCopies = "$copies", JobName = "$jobName";

    private static readonly TimeSpan PatternTime = TimeSpan.FromMilliseconds(500);

    private static readonly ILabelImporter[] PrintLanguages = [new ZplImporter(), new Epl2Importer(), new CpclImporter(), new TsplImporter(), new DplImporter(), new SbplImporter(), new JscriptImporter()];

    /// <summary>Liest den ganzen Inhalt.</summary>
    /// <param name="format">Aufbau.</param>
    /// <param name="bytes">Inhalt.</param>
    /// <param name="fileName">Dateiname; hilft bei Auftragsdateien.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="limit">Nur so viele Datensätze (Vorschau).</param>
    public static InputData Read(FormatDefinition format, byte[] bytes, string? fileName, CancellationToken ct, int? limit = null)
    {
        try
        {
            var data = format.Kind switch
            {
                InputFormat.None => new InputData([], [Row()]),
                InputFormat.Csv => Table(format, Decode(format, bytes), limit, ct),
                InputFormat.Fixed => Table(format, Decode(format, bytes), limit, ct),
                InputFormat.Json => Json(format, Decode(format, bytes), limit, ct),
                InputFormat.Xml => Xml(format, bytes, limit, ct),
                InputFormat.Text => Text(format, Decode(format, bytes), limit, ct),
                InputFormat.PrintData => Printed(bytes, fileName, limit, ct),
                InputFormat.Jobs => Jobs(bytes, fileName, limit, ct),
                InputFormat.Form => Form(Decode(format, bytes)),
                _ => throw Unreadable("format"),
            };
            return data.Fields.Count > MaxFields ? throw TooLarge() : data;
        }
        catch (DatabaseException ex)
        {
            throw ex.Kind == DatabaseErrorKind.TooLarge && ex.Message.Contains(MaxRecords.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal) ? TooMany() : Unreadable(ex.Message);
        }
        catch (Exception ex) when (ex is CommandFileException or LabelImportException or FormatException or DecoderFallbackException)
        {
            throw Unreadable(ex.Message);
        }
        catch (RegexMatchTimeoutException)
        {
            throw AutomationErrors.TooSlow.Error();
        }
    }

    /// <summary>Text der Eingabe im eingestellten Zeichensatz.</summary>
    public static string Decode(FormatDefinition format, byte[] bytes)
    {
        var encoding = TextFileReader.EncodingFor(new TextFileSettings { Encoding = format.Encoding }, bytes, out var preamble);
        var text = encoding.GetString(bytes, preamble, bytes.Length - preamble);
        // Ohne Kennung am Anfang ist „automatisch“ UTF-8; Umlaute aus älteren Programmen kämen als Ersatzzeichen an.
        return format.Encoding == FileEncoding.Auto && preamble == 0 && text.Contains('\uFFFD') ? CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(bytes) : text;
    }

    /// <summary>Schlägt anhand eines Beispiels den Aufbau vor.</summary>
    /// <param name="bytes">Beispiel.</param>
    /// <param name="fileName">Dateiname.</param>
    /// <param name="ct">Abbruch.</param>
    public static FormatDefinition Suggest(byte[] bytes, string? fileName, CancellationToken ct)
    {
        var format = new FormatDefinition();
        var text = Decode(format, bytes);
        var start = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n', '\u0002');
        if (start.Length == 0) return format with { Kind = InputFormat.None };
        if (start[0] is '{' or '[')
        {
            try
            {
                using var document = JsonDocument.Parse(start, JsonOptions);
                return format with { Kind = InputFormat.Json, RecordPath = JsonLists(document.RootElement).FirstOrDefault() };
            }
            catch (JsonException)
            {
                // sieht nur so aus
            }
        }
        if (start[0] == '<')
        {
            try
            {
                return format with { Kind = InputFormat.Xml, RecordPath = XmlLists(LoadXml(bytes, ct)).FirstOrDefault() };
            }
            catch (ApiException)
            {
                // sieht nur so aus
            }
        }
        var header = bytes.AsSpan(0, Math.Min(bytes.Length, 4096)).ToArray();
        if (PrintLanguages.Any(l => l.CanImport("", header)))
        {
            try
            {
                if (Printed(bytes, null, 1, ct).Fields.Count > 0) return format with { Kind = InputFormat.PrintData };
            }
            catch (Exception ex) when (ex is ApiException or LabelImportException)
            {
                // sieht nur so aus
            }
        }
        var lines = TextFileReader.PreviewLines(text, 50).Where(l => l.Length > 0).ToList();
        if (CommandFiles.Detect(fileName ?? "", text) == CommandFileFormat.Job) return format with { Kind = InputFormat.Jobs };
        var settings = TextFileReader.Suggest(text);
        if (lines.Count > 0 && lines[0].Contains(TextFileReader.Delimiter(settings), StringComparison.Ordinal))
        {
            return format with { Kind = InputFormat.Csv, Delimiter = settings.Delimiter == "\t" ? "\\t" : settings.Delimiter, Qualifier = settings.Qualifier, HeaderRow = settings.HeaderRow };
        }
        var breaks = lines.Count > 1 && lines.Select(l => l.Length).Distinct().Count() == 1 ? TextFileReader.SuggestBreaks(lines) : [];
        if (breaks.Count > 0)
        {
            var columns = TextFileReader.FieldsFromBreaks(breaks, lines.Max(l => l.Length), i => "Feld" + i.ToString(CultureInfo.InvariantCulture));
            return format with { Kind = InputFormat.Fixed, Columns = [.. columns.Select((c, i) => new ColumnDefinition($"F{i + 1}", (c.Offset ?? 0) + 1, c.Width ?? 0))] };
        }
        return format with { Kind = InputFormat.Text, Split = lines.Count > 1 ? TextSplit.Lines : TextSplit.Whole, Fields = [new TextField { Name = "F1", Find = TextFind.Position }] };
    }

    /// <summary>Listen in einem Beispiel, deren Einträge Datensätze sein können; die mit den meisten Einträgen zuerst.</summary>
    public static IReadOnlyList<string> RecordPaths(FormatDefinition format, byte[] bytes, CancellationToken ct)
    {
        try
        {
            if (format.Kind == InputFormat.Json)
            {
                using var document = JsonDocument.Parse(Decode(format, bytes), JsonOptions);
                return JsonLists(document.RootElement);
            }
            return format.Kind == InputFormat.Xml ? XmlLists(LoadXml(bytes, ct)) : [];
        }
        catch (Exception ex) when (ex is JsonException or ApiException)
        {
            return [];
        }
    }

    // ---- CSV und feste Breite ----

    private static InputData Table(FormatDefinition format, string text, int? limit, CancellationToken ct)
    {
        var isFixed = format.Kind == InputFormat.Fixed;
        var settings = new TextFileSettings
        {
            Structure = isFixed ? TextFileStructure.FixedWidth : TextFileStructure.Delimited, Delimiter = format.Delimiter, Qualifier = format.Qualifier,
            HeaderRow = !isFixed && format.HeaderRow, StartRow = format.StartRow,
        };
        List<DatabaseField> columns = isFixed ? [.. format.Columns.Select(c => new DatabaseField { Name = c.Name, Offset = c.From - 1, Width = c.Length })] : [];
        // Vor dem Zerlegen: Eine kleine Datei mit vielen Trennzeichen oder Spalten könnte sonst sehr viel Speicher belegen.
        if (columns.Count > MaxFields) throw TooLarge();
        var lines = 1L + text.AsSpan().Count('\n') + (text.Contains('\n', StringComparison.Ordinal) ? 0 : text.AsSpan().Count('\r'));
        if ((isFixed ? Math.Min(lines, limit ?? MaxRecords) * columns.Count : lines + text.AsSpan().Count(TextFileReader.Delimiter(settings))) > MaxValues) throw TooLarge();
        var set = TextFileReader.Parse(text, settings, columns, MaxRecords, limit, ct);
        var names = set.Columns.ToList();
        if (names.Count > MaxFields) throw TooLarge();
        // Kurze Zeilen zählen voll: Jedes Etikett kann jede Spalte benutzen.
        if ((long)names.Count * set.Rows.Count > MaxValues) throw TooLarge();
        if (!isFixed && !format.HeaderRow) for (var i = 0; i < Math.Min(names.Count, format.Columns.Count); i++) if (format.Columns[i].Name.Length > 0) names[i] = format.Columns[i].Name;
        var index = new Dictionary<string, int>(names.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < names.Count; i++) index[names[i]] = i; // von gleichnamigen Spalten gilt die letzte
        return new InputData(names, [.. set.Rows.Select(row => new TableRecord(index, row))]);
    }

    /// <summary>
    /// Zeile einer Tabelle. Die Spaltennamen gehören allen Zeilen gemeinsam. Kürzere Zeilen haben die übrigen Spalten leer, so liest sie jede
    /// Tabellenkalkulation; gespeichert wird das nicht.
    /// </summary>
    private sealed class TableRecord(Dictionary<string, int> index, string?[] values) : IReadOnlyDictionary<string, string>
    {
        public IEnumerable<string> Keys => index.Keys;

        public IEnumerable<string> Values => index.Values.Select(At);

        public int Count => index.Count;

        public string this[string key] => At(index[key]);

        public bool ContainsKey(string key) => index.ContainsKey(key);

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value)
        {
            value = index.TryGetValue(key, out var at) ? At(at) : null;
            return value is not null;
        }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => index.Select(i => KeyValuePair.Create(i.Key, At(i.Value))).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private string At(int at) => at < values.Length ? values[at] ?? "" : "";
    }

    // ---- JSON ----

    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 };

    private static InputData Json(FormatDefinition format, string text, int? limit, CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(text, JsonOptions);
            var collector = new Collector(limit, ct);
            var path = Path(format.RecordPath);
            // Eine Liste ganz außen ist auch ohne Angabe die Liste der Datensätze.
            if (document.RootElement.ValueKind == JsonValueKind.Array) foreach (var item in document.RootElement.EnumerateArray()) Walk(item, path, 0, "", []);
            else Walk(document.RootElement, path, 0, "", []);
            return collector.Data;

            void Walk(JsonElement element, string[] steps, int at, string prefix, List<(string Name, string Value, bool IsNumber)> outer)
            {
                if (collector.Full) return;
                if (at == steps.Length)
                {
                    var record = Row();
                    foreach (var (name, value, isNumber) in outer)
                    {
                        if (isNumber) record.SetNumber(name, value);
                        else record[name] = value;
                    }
                    Flatten(element, prefix, record);
                    collector.Add(record);
                    return;
                }
                if (element.ValueKind != JsonValueKind.Object || !Find(element, steps[at], out var next)) return;
                // Angaben oberhalb der Liste (Bestellnummer, Kunde) gelten für jeden Datensatz.
                var above = new List<(string, string, bool)>(outer);
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name == steps[at]) continue;
                    var record = Row();
                    if (property.Value.ValueKind == JsonValueKind.Array) continue;
                    Flatten(property.Value, Join(prefix, property.Name), record);
                    above.AddRange(record.Select(r => (r.Key, r.Value, record.IsNumber(r.Key))));
                }
                var inside = Join(prefix, steps[at]);
                if (next.ValueKind == JsonValueKind.Array) foreach (var item in next.EnumerateArray()) Walk(item, steps, at + 1, inside, above);
                else Walk(next, steps, at + 1, inside, above);
            }
        }
        catch (JsonException ex)
        {
            throw Unreadable(ex.Message);
        }
    }

    private static bool Find(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        return false;
    }

    private static void Flatten(JsonElement element, string name, ValueRecord record)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject()) Flatten(property.Value, Join(name, property.Name), record);
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray()) Flatten(item, Join(name, (++i).ToString(CultureInfo.InvariantCulture)), record);
                break;
            case JsonValueKind.Number:
                record.SetNumber(name.Length == 0 ? "value" : name, element.GetRawText());
                break;
            default:
                record[name.Length == 0 ? "value" : name] = element.ValueKind switch { JsonValueKind.Null => "", JsonValueKind.String => element.GetString()!, _ => element.GetRawText() };
                break;
        }
    }

    private static IReadOnlyList<string> JsonLists(JsonElement root)
    {
        var found = new List<(string Path, int Count)>();
        Search(root, "", 0);
        return [.. found.OrderByDescending(f => f.Count).ThenBy(f => f.Path.Length).Select(f => f.Path).Distinct().Take(50)];

        void Search(JsonElement element, string path, int depth)
        {
            if (depth > 8 || found.Count > 200) return;
            if (element.ValueKind == JsonValueKind.Array)
            {
                if (path.Length > 0 && element.GetArrayLength() > 0 && element[0].ValueKind == JsonValueKind.Object) found.Add((path, element.GetArrayLength()));
                foreach (var item in element.EnumerateArray().Take(3)) Search(item, path, depth + 1);
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject()) Search(property.Value, Join(path, property.Name), depth + 1);
            }
        }
    }

    // ---- XML ----

    private static XElement LoadXml(byte[] bytes, CancellationToken ct)
    {
        try
        {
            return SafeXml.Load(bytes, maxDepth: 65, maxCharacters: 0, ct);
        }
        catch (XmlException ex)
        {
            throw Unreadable(ex.Message);
        }
    }

    private static InputData Xml(FormatDefinition format, byte[] bytes, int? limit, CancellationToken ct)
    {
        var root = LoadXml(bytes, ct);
        var collector = new Collector(limit, ct);
        Walk(root, Path(format.RecordPath), 0, "", []);
        return collector.Data;

        void Walk(XElement element, string[] steps, int at, string prefix, List<(string Name, string Value)> outer)
        {
            if (collector.Full) return;
            if (at == steps.Length)
            {
                var record = Row();
                foreach (var (name, value) in outer) record[name] = value;
                Flatten(element, prefix, record);
                collector.Add(record);
                return;
            }
            var above = new List<(string, string)>(outer);
            above.AddRange(Attributes(element).Select(a => (Join(prefix, "@" + a.Name.LocalName), a.Value)));
            foreach (var group in element.Elements().Where(e => !Same(e, steps[at])).GroupBy(e => e.Name.LocalName))
            {
                if (group.Skip(1).Any()) continue; // andere Listen gehören nicht zum Datensatz
                var record = Row();
                Flatten(group.First(), Join(prefix, group.Key), record);
                above.AddRange(record.Select(r => (r.Key, r.Value)));
            }
            foreach (var child in element.Elements().Where(e => Same(e, steps[at]))) Walk(child, steps, at + 1, Join(prefix, child.Name.LocalName), above);
        }
    }

    private static bool Same(XElement element, string name) => element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<XAttribute> Attributes(XElement element) => element.Attributes().Where(a => !a.IsNamespaceDeclaration);

    private static void Flatten(XElement element, string name, Dictionary<string, string> record)
    {
        foreach (var attribute in Attributes(element)) record[Join(name, "@" + attribute.Name.LocalName)] = attribute.Value;
        if (!element.HasElements)
        {
            record[name.Length == 0 ? element.Name.LocalName : name] = element.Value;
            return;
        }
        foreach (var group in element.Elements().GroupBy(e => e.Name.LocalName))
        {
            var several = group.Skip(1).Any();
            var i = 0;
            foreach (var child in group) Flatten(child, several ? $"{Join(name, group.Key)}.{(++i).ToString(CultureInfo.InvariantCulture)}" : Join(name, group.Key), record);
        }
    }

    private static IReadOnlyList<string> XmlLists(XElement root)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        Search(root, "", 0);
        return [.. found.OrderByDescending(f => f.Value).ThenBy(f => f.Key.Length).Select(f => f.Key).Take(50)];

        void Search(XElement element, string path, int depth)
        {
            if (depth > 8 || found.Count > 200) return;
            foreach (var group in element.Elements().GroupBy(e => e.Name.LocalName))
            {
                var inside = Join(path, group.Key);
                var count = group.Count();
                if (count > 1) found[inside] = Math.Max(found.GetValueOrDefault(inside), count);
                foreach (var child in group.Take(3)) Search(child, inside, depth + 1);
            }
        }
    }

    // ---- Freier Text ----

    private static InputData Text(FormatDefinition format, string text, int? limit, CancellationToken ct)
    {
        var collector = new Collector(limit, ct);
        var number = 0;
        foreach (var part in Split(format, text))
        {
            if (collector.Full) break;
            number++;
            var lines = TextFileReader.PreviewLines(part, int.MaxValue);
            var record = Row();
            foreach (var field in format.Fields)
            {
                record[field.Name] = Extract(field, part, lines) ?? (field.Required ? throw AutomationErrors.FieldMissing.With(("field", field.Name), ("record", number)) : "");
            }
            collector.Add(record);
        }
        return collector.Data;
    }

    private static IEnumerable<string> Split(FormatDefinition format, string text)
    {
        switch (format.Split)
        {
            case TextSplit.Lines:
                return TextFileReader.PreviewLines(text, int.MaxValue).Where(l => !string.IsNullOrWhiteSpace(l));
            case TextSplit.Separator:
                return text.Split(SpecialCharacters.Decode(format.SplitText), StringSplitOptions.None).Where(p => !string.IsNullOrWhiteSpace(p));
            case TextSplit.StartsWith:
                var parts = new List<StringBuilder>();
                var begin = SpecialCharacters.Decode(format.SplitText);
                foreach (var line in TextFileReader.PreviewLines(text, int.MaxValue))
                {
                    if (line.StartsWith(begin, StringComparison.Ordinal)) parts.Add(new StringBuilder());
                    if (parts.Count > 0) parts[^1].Append(line).Append('\n'); // was vor dem ersten Datensatz steht, ist ein Kopf
                }
                return parts.Select(p => p.ToString());
            default:
                return string.IsNullOrWhiteSpace(text) ? [] : [text];
        }
    }

    private static string? Extract(TextField field, string text, IReadOnlyList<string> lines)
    {
        switch (field.Find)
        {
            case TextFind.Position:
                if (field.Line > lines.Count) return null;
                var line = lines[field.Line - 1];
                if (field.From > line.Length) return null;
                var rest = line[(field.From - 1)..];
                return field.Length > 0 && field.Length < rest.Length ? rest[..field.Length] : rest;
            case TextFind.Between:
                var after = SpecialCharacters.Decode(field.After);
                var start = text.IndexOf(after, StringComparison.Ordinal);
                if (start < 0) return null;
                start += after.Length;
                var end = string.IsNullOrEmpty(field.Before) ? text.AsSpan(start).IndexOfAny('\r', '\n') : text.AsSpan(start).IndexOf(SpecialCharacters.Decode(field.Before));
                if (end < 0 && !string.IsNullOrEmpty(field.Before)) return null;
                return end < 0 ? text[start..] : text.Substring(start, end);
            default:
                var match = Regex.Match(text, field.Pattern ?? "", RegexOptions.CultureInvariant | RegexOptions.Multiline, PatternTime);
                return !match.Success ? null : match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;
        }
    }

    // ---- Druckbefehle anderer Systeme ----

    private static InputData Printed(byte[] bytes, string? fileName, int? limit, CancellationToken ct)
    {
        var header = bytes.AsSpan(0, Math.Min(bytes.Length, 4096)).ToArray();
        var importer = PrintLanguages.FirstOrDefault(l => l.CanImport(fileName ?? "", header)) ?? throw Unreadable("ZPL, EPL, CPCL, TSPL, DPL, SBPL, JScript");
        using var stream = new MemoryStream(bytes);
        var document = importer.Import(stream, fileName ?? "", new ImportOptions { Culture = CultureInfo.CurrentUICulture }, ct).Document;
        var samples = document.Variables.ToDictionary(v => v.Name, Sample, StringComparer.OrdinalIgnoreCase);
        var collector = new Collector(limit, ct);
        foreach (var label in document.Labels)
        {
            if (collector.Full) break;
            var record = Row();
            var number = 0;
            foreach (var content in label.Pages.SelectMany(p => p.Items).SelectMany(ItemTree.SelfAndDescendants).Select(i => i switch { TextItemBase text => text.Content, BarcodeItem code => code.Content, _ => null }).OfType<string>())
            {
                record[$"F{(++number).ToString(CultureInfo.InvariantCulture)}"] = Plain(content, samples);
            }
            collector.Add(record);
        }
        return collector.Data;

        static string Plain(string content, Dictionary<string, string> samples)
        {
            var template = Template.Parse(content);
            return template.IsValid && template.ReferencedNames.All(samples.ContainsKey) ? template.Render(samples) : content;
        }

        static string Sample(Variable variable) => variable switch { PromptVariable prompt => prompt.DefaultValue, _ => "" };
    }

    // ---- Auftragsdateien ----

    private static InputData Jobs(byte[] bytes, string? fileName, int? limit, CancellationToken ct)
    {
        var jobs = CommandFiles.Parse(CommandFiles.Decode(bytes), fileName ?? "", CommandFileFormat.Auto, null, ct);
        var collector = new Collector(limit, ct);
        foreach (var job in jobs)
        {
            if (collector.Full) break;
            var record = Row();
            record[JobTemplate] = job.Template ?? "";
            record[JobPrinter] = job.Printer ?? "";
            record[JobQuantity] = (job.Quantity ?? 1).ToString(CultureInfo.InvariantCulture);
            record[JobCopies] = (job.Copies ?? 1).ToString(CultureInfo.InvariantCulture);
            record[JobName] = job.JobName ?? "";
            foreach (var (name, value) in job.Variables) record[name] = value;
            collector.Add(record);
        }
        return collector.Data;
    }

    private static InputData Form(string text)
    {
        var record = Row();
        foreach (var pair in text.Trim().Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            record[WebUtility.UrlDecode(equals < 0 ? pair : pair[..equals])] = equals < 0 ? "" : WebUtility.UrlDecode(pair[(equals + 1)..]);
        }
        return new InputData([.. record.Keys], [record]);
    }

    // ---- Gemeinsames ----

    private static ValueRecord Row() => new();

    private static string Join(string prefix, string name) => prefix.Length == 0 ? name : $"{prefix}.{name}";

    private static string[] Path(string? path) => string.IsNullOrWhiteSpace(path) ? [] : path.Trim().Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static ApiException Unreadable(string detail) => AutomationErrors.InputUnreadable.With(("detail", detail.Length > 500 ? detail[..500] : detail));

    private static ApiException TooLarge() => AutomationErrors.TooManyValues.With(("fields", MaxFields), ("values", MaxValues));

    private static ApiException TooMany() => AutomationErrors.TooManyRecords.With(("max", MaxRecords));

    /// <summary>Sammelt Datensätze samt der Feldnamen und hält die Grenzen ein.</summary>
    private sealed class Collector(int? limit, CancellationToken ct)
    {
        private readonly List<IReadOnlyDictionary<string, string>> _records = [];
        private readonly List<string> _fields = [];
        private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);
        private long _values;

        public bool Full => limit is { } max && _records.Count >= max;

        public InputData Data => new(_fields, _records);

        public void Add(Dictionary<string, string> record)
        {
            ct.ThrowIfCancellationRequested();
            // Angaben oberhalb der Liste stehen in jedem Datensatz; eine kleine Datei könnte sonst sehr viel Speicher belegen.
            if (_records.Count >= MaxRecords) throw TooMany();
            if ((_values += record.Count) > MaxValues) throw TooLarge();
            foreach (var name in record.Keys) if (_known.Add(name)) _fields.Add(name);
            _records.Add(record);
        }
    }
}
