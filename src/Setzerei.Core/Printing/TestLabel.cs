// SPDX-License-Identifier: MIT
using System.Globalization;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Plakette.Core.Printing.Languages;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;

namespace Setzerei.Core.Printing;

/// <summary>Testetikett für einen Drucker.</summary>
/// <param name="Printer">Drucker oder Verbund, Kennung oder Name.</param>
/// <param name="WidthMm">Breite; ohne Angabe die des eingelegten Materials, sonst <see cref="TestLabel.DefaultWidthMm"/>.</param>
/// <param name="HeightMm">Höhe; ohne Angabe die des eingelegten Materials, sonst <see cref="TestLabel.DefaultHeightMm"/>.</param>
/// <param name="IdempotencyKey">Wie bei <see cref="PrintRequest.IdempotencyKey"/>.</param>
/// <param name="Source">Woher der Wunsch kommt, für die Sperre von Automatiken; im Auftrag steht immer <see cref="PrintSource.Test"/>.</param>
public sealed record TestLabelRequest(string? Printer, double? WidthMm = null, double? HeightMm = null, string? IdempotencyKey = null, PrintSource Source = PrintSource.Web);

/// <summary>
/// Baut das Testetikett: ein Rahmen bis an den Rand, damit ein Versatz auffällt, der Name des Druckers, Sprache, Auflösung, Größe und Zeit, dazu ein
/// Strichcode, wenn Platz ist. Es braucht keine Vorlage und zeigt, ob Verbindung, Sprache und Auflösung stimmen.
/// </summary>
public static class TestLabel
{
    /// <summary>Breite, wenn am Drucker kein Material eingetragen ist.</summary>
    public const double DefaultWidthMm = 50;

    /// <summary>Höhe, wenn am Drucker kein Material eingetragen ist.</summary>
    public const double DefaultHeightMm = 25;

    /// <summary>Kleinste Seite.</summary>
    public const double MinMm = 10;

    /// <summary>Größte Seite; ein Testetikett soll keine halbe Rolle verbrauchen.</summary>
    public const double MaxMm = 300;

    /// <summary>Vorlage für dieses Gerät, mit der Fassung eines Vorgangs und ohne Zugriff auf die Ablage.</summary>
    internal static GuardedTemplate Open(PrinterInfo printer, double width, double height, string title, DateTimeOffset now, CultureInfo culture) => new()
    {
        Source = new TemplateFile
        {
            File = new LibraryFileRef { Id = "", Name = title, Path = title, Kind = LibraryFileKind.Template, Revision = "" }, RevisionId = "", Revision = "", Published = false, ContentSha256 = "", TemplateHash = "", Content = [],
        },
        Document = Document(printer, width, height, title, now, culture),
        ReadFile = _ => throw new FileNotFoundException(),
        Limits = new TemplateLimits { MaxLabels = 1 },
    };

    private static LabelDocument Document(PrinterInfo printer, double width, double height, string title, DateTimeOffset now, CultureInfo culture)
    {
        var label = new LabelDefinition { Name = "Test", Setup = new LabelSetup { WidthMm = width, HeightMm = height, Dpi = printer.Dpi } };
        if (printer.Definition.LoadedMedia?.Media is { } media) label.Setup.Media = media;
        var scale = Math.Clamp(Math.Min(width / DefaultWidthMm, height / DefaultHeightMm), 0.4, 3);
        var (edge, x) = (0.5, 1 + (1.5 * scale));
        var room = width - (2 * x);
        var language = PrinterLanguageCatalog.Implemented.FirstOrDefault(l => l.Language == printer.Language)?.DisplayName() ?? printer.Language.ToString();
        var items = new List<LabelItem>
        {
            new RectangleItem { X = edge, Y = edge, WidthMm = width - (2 * edge), HeightMm = height - (2 * edge), ThicknessMm = 0.4 },
            Text(2, title, 2.6),
            Text(5.6, printer.Name, 5, bold: true), // fett geht als Grafik hinaus und kennt deshalb jede Schrift
            Text(12, string.Create(culture, $"{language}, {printer.Dpi} dpi, {width:0.#} x {height:0.#} mm"), 2.4),
            Text(15.6, now.ToString("g", culture), 2.4),
        };
        var top = 19 * scale;
        var space = height - top - x;
        if (space >= 3 && room >= 30) items.Add(new BarcodeItem { X = x, Y = top, Content = "TEST", HeightMm = Math.Min(space, 15), ModuleWidthDots = printer.Dpi >= 300 ? 3 : 2, Symbology = Symbology.Code128, HumanReadable = HumanReadablePosition.None });
        for (var i = 0; i < items.Count; i++)
        {
            items[i].Id = items[i].Name = $"test-{i + 1}";
            label.Pages[0].Items.Add(items[i]);
        }
        return new LabelDocument { Labels = [label] };

        TextItem Text(double y, string text, double font, bool bold = false) => new()
        {
            X = x, Y = y * scale, Content = Template.Escape(text).Replace("<", "<<", StringComparison.Ordinal), FontHeightMm = Math.Max(1.4, font * scale), Bold = bold,
            BoxWidthMm = room, AutoFit = TextAutoFit.FontSize, AutoFitMinFontMm = 1,
        };
    }
}
