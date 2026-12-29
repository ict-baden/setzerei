// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Setzerei.Core.Printing;

/// <summary>
/// Löst einzelne Etiketten aus fertigem ZPL, ohne etwas neu zu erzeugen. Das geht nur, wenn sich der Aufbau sicher deuten lässt: je
/// Etikett ein Format <c>^XA … ^XZ</c> oder ein einziges Format für lauter gleiche Etiketten. In allen anderen Fällen lieber keine Antwort
/// als eine falsche.
/// </summary>
internal static partial class ZplFormats
{
    /// <summary>Druckdaten für ausgewählte Etiketten.</summary>
    /// <param name="data">ZPL des ganzen Auftrags.</param>
    /// <param name="labels">Gewünschte Etiketten ab 1, aufsteigend.</param>
    /// <param name="quantity">Verschiedene Etiketten des Auftrags.</param>
    /// <param name="copies">Kopien je Etikett im Auftrag.</param>
    /// <param name="newCopies">Kopien je Etikett im Ergebnis.</param>
    /// <returns><c>null</c>, wenn sich die Etiketten nicht herauslösen lassen.</returns>
    public static byte[]? Select(byte[] data, IReadOnlyList<int> labels, int quantity, int copies, int newCopies)
    {
        var text = Encoding.Latin1.GetString(data);
        // Umbelegte Steuerzeichen und Zähler im Drucker: Die Zerlegung wäre geraten.
        if (Ambiguous().IsMatch(text)) return null;
        var formats = new List<(int Start, int End, int CountAt, int CountLength, int Count)>();
        for (var at = 0; (at = text.IndexOf("^XA", at, StringComparison.Ordinal)) >= 0;)
        {
            var end = text.IndexOf("^XZ", at, StringComparison.Ordinal);
            if (end < 0) return null;
            end += 3;
            var counts = Quantity().Matches(text[at..end]);
            if (counts.Count != 1) return null;
            var number = counts[0].Groups[1];
            if (!int.TryParse(number.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var count)) return null;
            formats.Add((at, end, at + number.Index, number.Length, count));
            at = end;
        }
        var each = formats.Count == quantity && formats.TrueForAll(f => f.Count == copies);
        var same = formats.Count == 1 && formats[0].Count == (long)quantity * copies;
        if (!each && !same) return null;

        var result = new StringBuilder(text.Length);
        var chosen = labels.ToHashSet();
        var copied = 0;
        for (var i = 0; i < formats.Count; i++)
        {
            var format = formats[i];
            result.Append(text, copied, format.Start - copied); // Schriften und Bilder vor dem Format bleiben immer dabei
            copied = format.End;
            if (each && !same && !chosen.Contains(i + 1)) continue;
            var count = same ? (long)labels.Count * newCopies : newCopies;
            if (count > 99_999_999) return null;
            result.Append(text, format.Start, format.CountAt - format.Start).Append(count.ToString(CultureInfo.InvariantCulture))
                .Append(text, format.CountAt + format.CountLength, format.End - format.CountAt - format.CountLength);
        }
        result.Append(text, copied, text.Length - copied);
        return Encoding.Latin1.GetBytes(result.ToString());
    }

    [GeneratedRegex(@"\^PQ(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex Quantity();

    [GeneratedRegex(@"[\^~]C[CDT]|\^SN|\^SF|\^DF|\^XF", RegexOptions.CultureInvariant)]
    private static partial Regex Ambiguous();
}
