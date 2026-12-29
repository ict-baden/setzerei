// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Api;

/// <summary>Schreibt den Bericht über Vorlagen als JSON, XML oder als Tabelle mit einer Zeile je Etikett.</summary>
internal static class ReportFile
{
    /// <summary>Elemente einer Liste im XML: <c>texts</c> enthält <c>text</c>.</summary>
    private static readonly Dictionary<string, string> Singular = new(StringComparer.Ordinal)
    {
        ["labels"] = "label", ["texts"] = "text", ["barcodes"] = "barcode", ["images"] = "image", ["variables"] = "variable", ["steps"] = "step", ["tags"] = "tag", ["sameAs"] = "path",
    };

    /// <summary>Schreibt den Bericht fortlaufend in die Antwort.</summary>
    public static async Task WriteAsync(HttpContext context, IAccess access, ReportService reports, ReportInput input, string? format, CancellationToken ct)
    {
        format ??= "json";
        if (format is not ("json" or "xml" or "csv")) throw ListRequest.BadParameter("format");
        var plan = await reports.PlanAsync(access, input, ct);
        var language = await ExportStream.LanguageAsync(context, context.RequestServices.GetRequiredService<ISettings>());
        var now = context.RequestServices.GetRequiredService<Clock>().Now;
        var name = string.Create(CultureInfo.InvariantCulture, $"{(plan.Count == 1 ? Path.GetFileNameWithoutExtension(plan[0].File.Name) : "library")}-report-{now:yyyy-MM-dd}.{format}");
        var file = ExportStream.Start(context, name, format switch { "json" => "application/json; charset=utf-8", "xml" => "application/xml; charset=utf-8", _ => "text/csv; charset=utf-8" });
        var items = reports.ReadAsync(access, plan, input.Previews && format != "csv", language, ct);
        var created = Times.Format(now);
        switch (format)
        {
            case "json":
                await file.WriteAsync($"{{\"createdAt\":\"{created}\",\"templates\":[");
                var first = true;
                await foreach (var item in items)
                {
                    await file.WriteAsync((first ? "\n" : ",\n") + JsonSerializer.Serialize(item, SetzereiJson.Api));
                    first = false;
                }
                await file.WriteAsync("\n]}\n");
                break;
            case "xml":
                await file.WriteAsync($"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<templates createdAt=\"{created}\">\n");
                await foreach (var item in items) await file.WriteAsync(Xml(item) + "\n");
                await file.WriteAsync("</templates>\n");
                break;
            default:
                var texts = await ExportTexts.CreateAsync(context);
                await file.WriteAsync(Csv.ByteOrderMark + Csv.Line(texts.Separator, Columns.Select(c => texts.Get(c.Key))));
                await foreach (var item in items)
                {
                    foreach (var label in item.Labels) await file.WriteAsync(Csv.Line(texts.Separator, Columns.Select(c => c.Value((item, label)))));
                }
                break;
        }
        await file.FlushAsync();
    }

    private static readonly ExportColumn<(TemplateReportItem Item, ReportLabel Label)>[] Columns =
    [
        new("library.report.path", r => r.Item.Path), new("library.report.label", r => r.Label.Name), new("library.field.description", r => r.Item.Description ?? r.Label.Description),
        new("library.field.tags", r => string.Join(", ", r.Item.Tags)), new("library.field.revision", r => r.Item.Revision), new("library.report.checkedInAt", r => r.Item.CheckedInAt), new("library.report.checkedInBy", r => r.Item.CheckedInBy),
        new("library.report.comment", r => r.Item.Comment), new("library.report.step", r => r.Item.Step), new("library.report.width", r => r.Label.Width), new("library.report.height", r => r.Label.Height), new("library.report.dpi", r => r.Label.Dpi),
        new("library.report.printer", r => r.Label.Printer), new("library.report.texts", r => Join(r.Label.Texts.Select(t => t.Content))), new("library.report.fonts", r => string.Join(", ", r.Label.Texts.Select(t => t.Font).OfType<string>().Distinct())),
        new("library.report.barcodes", r => Join(r.Label.Barcodes.Select(b => $"{b.Type}: {b.Content}"))), new("library.report.images", r => Join(r.Label.Images.Select(i => i.Path ?? i.Name).OfType<string>())),
        new("library.report.variables", r => string.Join(", ", r.Label.Variables.Select(v => v.Name))), new("library.report.sameAs", r => Join(r.Item.SameAs)),
    ];

    private static string Join(IEnumerable<string> values) => string.Join(" | ", values.Select(v => v.ReplaceLineEndings(" ")));

    private static string Xml(TemplateReportItem item)
    {
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = true, ConformanceLevel = ConformanceLevel.Fragment }))
        {
            Write(writer, "template", JsonSerializer.SerializeToNode(item, SetzereiJson.Api));
        }
        return text.ToString();
    }

    private static void Write(XmlWriter writer, string name, JsonNode? node)
    {
        if (node is null) return;
        writer.WriteStartElement(name);
        switch (node)
        {
            case JsonObject values:
                foreach (var (key, value) in values) Write(writer, key, value);
                break;
            case JsonArray list:
                foreach (var value in list) Write(writer, Singular[name], value);
                break;
            default:
                // Steuerzeichen kennt XML nicht; in Barcodes kommen sie vor.
                var plain = node.ToString();
                writer.WriteString(plain.All(XmlConvert.IsXmlChar) ? plain : string.Concat(plain.Select(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c) ? c : '\uFFFD')));
                break;
        }
        writer.WriteEndElement();
    }
}
