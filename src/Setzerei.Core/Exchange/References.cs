// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Findet und ersetzt Verweise in den Aufbauten von Web-Anwendungen und Automatiken. Kennungen sind an ihrer Form zu erkennen und stehen überall;
/// Namen und Pfade gelten nur dort, wo eine Automatik Vorlage oder Drucker fest nennt.
/// </summary>
internal static class References
{
    /// <summary>Alle Texte, die ein Verweis sein können, mit der Angabe, ob sie als Name dastehen.</summary>
    public static IReadOnlyList<(string Text, ReferencePlace Place)> Candidates(JsonNode? document)
    {
        var found = new List<(string, ReferencePlace)>();
        Visit(document, "", (text, place) =>
        {
            found.Add((text, place));
            return null;
        });
        return [.. found.Distinct()];
    }

    /// <summary>Ersetzt Verweise; <paramref name="map"/> liefert den neuen Text oder <c>null</c> für „bleibt“.</summary>
    public static void Replace(JsonNode? document, Func<string, ReferencePlace, string?> map) => Visit(document, "", map);

    private static void Visit(JsonNode? node, string path, Func<string, ReferencePlace, string?> visit)
    {
        switch (node)
        {
            case JsonObject item:
                foreach (var (name, value) in item.ToList())
                {
                    if (Text(value) is { } text)
                    {
                        if (Find(text, $"{path}.{name}", item) is { } changed) item[name] = changed;
                    }
                    else Visit(value, $"{path}.{name}", visit);
                }
                break;
            case JsonArray list:
                for (var i = 0; i < list.Count; i++)
                {
                    if (Text(list[i]) is { } text)
                    {
                        if (Find(text, path, null) is { } changed) list[i] = changed;
                    }
                    else Visit(list[i], path, visit);
                }
                break;
        }

        string? Find(string text, string at, JsonObject? parent)
        {
            if (Ids.IsValid(text)) return visit(text, ReferencePlace.Id);
            if (text.Length is 0 or > 1000 || text.Contains('{', StringComparison.Ordinal) || Text(parent?["kind"]) is not (null or "text")) return null;
            return at.EndsWith(".template.source", StringComparison.Ordinal) ? visit(text, ReferencePlace.TemplatePath) : at.EndsWith(".printer.source", StringComparison.Ordinal) ? visit(text, ReferencePlace.PrinterName) : null;
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>Wie ein Verweis dasteht.</summary>
internal enum ReferencePlace
{
    /// <summary>Kennung.</summary>
    Id,

    /// <summary>Pfad einer Vorlage.</summary>
    TemplatePath,

    /// <summary>Name eines Druckers.</summary>
    PrinterName,
}
