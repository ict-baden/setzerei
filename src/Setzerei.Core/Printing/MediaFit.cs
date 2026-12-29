// SPDX-License-Identifier: MIT
using Plakette.Core.Model;
using Plakette.Core.Printing.Jobs;
using Setzerei.Core.Printers;

namespace Setzerei.Core.Printing;

/// <summary>Platz, den ein Druck auf dem Material braucht: eine Reihe Etiketten samt Rändern. Ohne Höhe ist die Länge veränderlich.</summary>
internal sealed record PrintPaper(double WidthMm, double? HeightMm)
{
    /// <summary>Bedarf eines Etiketts.</summary>
    public static PrintPaper Of(LabelSetup setup)
    {
        var page = JobGeometry.For(setup);
        return new PrintPaper(page.PageWidthMm, setup.VariableLength is null ? page.PageHeightMm : null);
    }
}

/// <summary>
/// Vergleicht den Platzbedarf mit dem eingelegten Material. Das Material trägt jemand am Drucker ein; ohne Angabe gibt es keine Aussage. Auf
/// gestanzten Etiketten muss die Größe stimmen: Zu große werden beschnitten, zu kleine sitzen falsch. Endlosmaterial darf breiter sein.
/// </summary>
internal static class MediaFit
{
    /// <summary>Passt es? Null, wenn das Material oder sein Maß nicht bekannt ist.</summary>
    public static bool? Check(PrintPaper paper, PrinterMedia? media)
    {
        if (media is null) return null;
        if (media.Media == MediaType.Continuous) return media.WidthMm is { } roll ? paper.WidthMm <= roll + Tolerance(roll) : null;
        var width = media.WidthMm is { } w ? Same(paper.WidthMm, w) : (bool?)null;
        var height = media.LengthMm is { } l && paper.HeightMm is { } h ? Same(h, l) : (bool?)null;
        if (width == false || height == false) return false;
        return width;
    }

    // Vorlagen für Rollen in Zoll sind oft auf ganze Millimeter gerundet: 100 × 150 für 101,6 × 152,4.
    private static double Tolerance(double mm) => Math.Max(1.5, mm * 0.02);

    private static bool Same(double label, double media) => Math.Abs(label - media) <= Tolerance(media);
}
