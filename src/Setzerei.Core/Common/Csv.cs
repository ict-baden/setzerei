// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;

namespace Setzerei.Core;

/// <summary>
/// Schreibt CSV-Zeilen (RFC 4180) für Tabellenprogramme. Werte, die dort als Formel gelten würden, bekommen einen Apostroph vorangestellt.
/// </summary>
public static class Csv
{
    /// <summary>Kennung am Dateianfang, damit Tabellenprogramme UTF-8 erkennen.</summary>
    public const string ByteOrderMark = "\uFEFF";

    /// <summary>Übliches Trennzeichen: Semikolon, wo das Komma die Nachkommastellen trennt.</summary>
    public static char Separator(string language) => language is "de" or "es" or "fr" ? ';' : ',';

    /// <summary>Eine Zeile samt Umbruch. Zeiten in ISO 8601 (UTC), Zahlen mit Punkt.</summary>
    public static string Line(char separator, params IEnumerable<object?> values)
    {
        var line = new StringBuilder();
        var first = true;
        foreach (var value in values)
        {
            if (!first) line.Append(separator);
            first = false;
            Append(line, separator, value);
        }
        return line.Append("\r\n").ToString();
    }

    /// <summary>
    /// Liest Text im CSV-Format. Das Trennzeichen (Semikolon, Komma oder Tabulator) ergibt sich aus der ersten Zeile; leere Zeilen fallen weg.
    /// Ein von <see cref="Line"/> vorangestelltes Hochkomma wird wieder entfernt. Wirft <see cref="FormatException"/>, wenn ein Anführungszeichen
    /// nicht geschlossen ist.
    /// </summary>
    public static IReadOnlyList<CsvRow> Parse(string text)
    {
        if (text.StartsWith(ByteOrderMark, StringComparison.Ordinal)) text = text[1..];
        var separator = SeparatorOf(text);
        var rows = new List<CsvRow>();
        var values = new List<string>();
        var value = new StringBuilder();
        var (line, start, quoted, wasQuoted) = (1, 1, false, false);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '\n') line++;
                if (c != '"') value.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') value.Append(text[++i]);
                else quoted = false;
            }
            else if (c == '"' && value.ToString().Trim().Length == 0)
            {
                value.Clear();
                (quoted, wasQuoted) = (true, true);
            }
            else if (c == separator) End();
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                EndRow();
                start = ++line;
            }
            else value.Append(c);
        }
        if (quoted) throw new FormatException($"Zeile {start}: Anführungszeichen nicht geschlossen.");
        EndRow();
        return rows;

        void End()
        {
            var item = wasQuoted ? value.ToString() : value.ToString().Trim();
            if (item.Length > 1 && item[0] == '\'' && item[1] is '=' or '+' or '-' or '@' or '\t' or '\r') item = item[1..];
            values.Add(item);
            value.Clear();
            wasQuoted = false;
        }

        void EndRow()
        {
            End();
            if (values.Any(v => v.Length > 0)) rows.Add(new CsvRow(start, [.. values]));
            values.Clear();
        }
    }

    private static char SeparatorOf(string text)
    {
        var counts = new Dictionary<char, int> { [';'] = 0, [','] = 0, ['\t'] = 0 };
        var quoted = false;
        foreach (var c in text.TrimStart('\r', '\n'))
        {
            if (c == '"') quoted = !quoted;
            else if (quoted) continue;
            else if (c is '\r' or '\n') break;
            else if (counts.TryGetValue(c, out var count)) counts[c] = count + 1;
        }
        return counts.MaxBy(c => c.Value).Key;
    }

    private static void Append(StringBuilder line, char separator, object? value)
    {
        var text = value switch
        {
            null => "",
            string s => Harmless(s),
            DateTimeOffset time => Times.Format(time),
            bool flag => flag ? "1" : "0",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => Harmless(value.ToString() ?? ""),
        };
        if (text.Length == 0) return;
        if (text.IndexOfAny([separator, '"', '\r', '\n']) < 0 && text[0] != ' ' && text[^1] != ' ') line.Append(text);
        else line.Append('"').Append(text.Replace("\"", "\"\"")).Append('"');
    }

    private static string Harmless(string text) => text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + text : text;
}

/// <summary>Zeile einer CSV-Datei.</summary>
/// <param name="Number">Nummer der ersten Textzeile, ab 1.</param>
/// <param name="Values">Werte.</param>
public sealed record CsvRow(int Number, IReadOnlyList<string> Values);
