// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Text;
using Setzerei.Core.Data;

namespace Setzerei.Core.Library;

/// <summary>Zerlegter Suchtext.</summary>
/// <param name="Terms">Freie Wörter; jedes muss vorkommen.</param>
/// <param name="Filters">Bedingungen der Form <c>feld:wert</c>.</param>
internal sealed record SearchText(IReadOnlyList<string> Terms, IReadOnlyList<ListFilter> Filters);

/// <summary>
/// Felder der Dateiliste und ihre Schreibweise im Suchtext: <c>font:Arial barcodeType:ean13 width:100 text:"Zum Mond"</c>. Alles gilt zugleich. Was
/// kein Feld nennt, bleibt ein gewöhnliches Wort.
/// </summary>
internal static class LibrarySearch
{
    private const int MaxTerms = 20;

    /// <summary>Felder, die in einer Vorlage nachsehen, mit Art und Spalte im Suchverzeichnis.</summary>
    private static readonly (string Name, string Kind, string Column)[] Inside =
    [
        ("printer", ContentIntake.Printer, "value"),
        ("text", "text", "value"), ("textName", "text", "name"), ("font", ContentIntake.Font, "value"),
        ("barcode", ContentIntake.BarcodeContent, "value"), ("barcodeName", "barcode", "name"), ("barcodeType", ContentIntake.BarcodeType, "value"),
        ("image", "image", "value"), ("imageName", "image", "name"),
        ("variable", ContentIntake.VariableType, "name"), ("variableType", ContentIntake.VariableType, "value"), ("variableDescription", ContentIntake.VariableDescription, "value"),
        ("variablePrompt", ContentIntake.VariablePrompt, "value"), ("variableDefault", ContentIntake.VariableDefault, "value"),
    ];

    /// <summary>Felder, die im Suchtext nicht „enthält“ bedeuten, sondern gleich, größer oder kleiner.</summary>
    private static readonly string[] Exact = ["width", "height", "kind", "tag"];

    private static readonly Dictionary<string, string> Names = Inside.Select(f => f.Name).Concat(Exact).Concat(["name", "description", "updatedBy"]).ToDictionary(n => n, StringComparer.OrdinalIgnoreCase);

    // Je Form der Bedingung für Entwürfe eine; davon gibt es nur eine Handvoll.
    private static readonly ConcurrentDictionary<string, ListDefinition> Lists = new(StringComparer.Ordinal);

    /// <summary>Dieses Feld verrät etwas über den Inhalt; danach suchen darf nur, wer ihn lesen darf.</summary>
    public static bool IsInside(string field) => field is "width" or "height" || Inside.Any(f => f.Name == field);

    /// <summary>
    /// Die Dateiliste. <paramref name="drafts"/> ist die Bedingung dafür, dass der Handelnde Entwürfe des Ordners sieht: Alle anderen finden nur, was
    /// in der veröffentlichten Revision steht.
    /// </summary>
    public static ListDefinition Files(string drafts) => Lists.GetOrAdd(drafts, static drafts =>
    {
        var shown = $"(CASE WHEN {drafts} THEN l.content_sha256 ELSE p.content_sha256 END)";
        var list = new ListDefinition(FileView.Columns, FileView.From, "f.id")
            .Text("name", "f.name", "f.name_key").Token("kind", "f.kind").Number("size", "l.size").Time("updatedAt", "f.updated_at").Time("createdAt", "f.created_at")
            .Flag("retired", "f.retired").Token("checkedOutBy", "c.owner_id").Token("published", "f.published_id", sortable: false)
            .Flag("draft", "(CASE WHEN f.published_id = f.latest_id THEN 0 ELSE 1 END)")
            .Flag("problems", "(CASE WHEN l.issues = '[]' THEN 0 ELSE 1 END)")
            .Related("tag", "EXISTS (SELECT 1 FROM library_tags t WHERE t.target_kind = 'file' AND t.target_id = f.id AND t.name_key {0})")
            .Text("description", "f.description", sortable: false)
            .Text("updatedBy", $"(CASE WHEN {drafts} THEN f.updated_by ELSE p.published_by END)", sortable: false)
            .Related("step", $"EXISTS (SELECT 1 FROM approval_states s WHERE s.revision_id = (CASE WHEN {drafts} THEN l.id ELSE p.id END) AND s.step_id {{0}})")
            .Decimal("width", $"(SELECT x.width FROM library_contents x WHERE x.content_sha256 = {shown})")
            .Decimal("height", $"(SELECT x.height FROM library_contents x WHERE x.content_sha256 = {shown})")
            .DefaultSort("name");
        foreach (var (name, kind, column) in Inside)
        {
            list.RelatedText(name, $"EXISTS (SELECT 1 FROM library_index i WHERE i.content_sha256 = {shown} AND i.kind = '{kind}' AND {{FOLD COALESCE(i.{column}, '')}} {{0}})");
        }
        return list;
    });

    /// <summary>Tabelle, Wert und Anzeigename eines Feldes, dessen vorkommende Werte sich auflisten lassen; <c>null</c>, wenn es das nicht gibt.</summary>
    public static (string Join, string Value, string Label, string LabelKey)? FacetOf(string field, string drafts) => field switch
    {
        "tag" => ("library_tags v ON v.target_kind = 'file' AND v.target_id = f.id", "v.name_key", "v.name", "NULL"),
        "step" => ($"approval_states v ON v.revision_id = (CASE WHEN {drafts} THEN l.id ELSE p.id END) JOIN approval_steps w ON w.id = v.step_id", "v.step_id", "w.name", "w.text_key"),
        "printer" or "font" or "barcodeType" or "variable" when Inside.First(f => f.Name == field) is var (_, kind, column) =>
            ($"library_index v ON v.content_sha256 = (CASE WHEN {drafts} THEN l.content_sha256 ELSE p.content_sha256 END) AND v.kind = '{kind}'", $"COALESCE(v.{column}, '')", $"COALESCE(v.{column}, '')", "NULL"),
        _ => null,
    };

    /// <summary>Bringt Bedingungen in die Form der Spalten: Stichwörter gefaltet, Personen als Teil von <c>art|kennung|name</c>.</summary>
    public static IEnumerable<ListFilter> Normalize(IEnumerable<ListFilter> filters) => filters.Select(f => f switch
    {
        { Field: "tag" } when !f.Condition.Contains("null", StringComparison.Ordinal) => f with { Condition = NameKey.Of(f.Condition) },
        { Field: "updatedBy" } when Ids.IsValid(f.Condition) => f with { Condition = $"~|{f.Condition}|" },
        _ => f,
    });

    /// <summary>Nur die Wörter eines Suchtextes, ohne Felder.</summary>
    public static IReadOnlyList<string> Words(string? text) => Parse(text, fields: false).Terms;

    /// <summary>Zerlegt einen Suchtext in Wörter und Bedingungen; in Anführungszeichen gilt genau diese Folge.</summary>
    public static SearchText Parse(string? text, bool fields = true)
    {
        var terms = new List<string>();
        var filters = new List<ListFilter>();
        var current = new StringBuilder();
        string? field = null;
        var quoted = false;
        foreach (var c in text ?? "")
        {
            if (c == '\0') throw Bad();
            if (c is '"' or '„' or '“' or '”')
            {
                if (!quoted && current.Length > 0) Flush();
                quoted = !quoted;
                if (!quoted) Flush();
            }
            else if (char.IsWhiteSpace(c) && !quoted) Flush();
            else if (fields && c == ':' && !quoted && field is null && Names.TryGetValue(current.ToString(), out var name))
            {
                field = name;
                current.Clear();
            }
            else current.Append(c);
        }
        Flush();
        return terms.Count + filters.Count <= MaxTerms ? new SearchText(terms, filters) : throw Bad();

        void Flush()
        {
            var value = current.ToString();
            current.Clear();
            if (string.IsNullOrWhiteSpace(value))
            {
                // „text:“ ohne Wert ist noch keine Bedingung: So sucht niemand, so tippt man.
                if (!quoted) field = null;
                return;
            }
            if (field is "width" or "height")
            {
                value = value.Replace(',', '.');
                // Beim Tippen von „width:>=“ steht noch keine Zahl da.
                if (double.TryParse(value.TrimStart('<', '>', '='), System.Globalization.CultureInfo.InvariantCulture, out _)) filters.Add(new ListFilter(field, value));
            }
            else if (field is null) terms.Add(value);
            else filters.Add(new ListFilter(field, Exact.Contains(field) ? value : "~" + value));
            field = null;
        }
    }

    private static ApiException Bad() => CommonErrors.BadRequest.With(("name", "q"));
}
