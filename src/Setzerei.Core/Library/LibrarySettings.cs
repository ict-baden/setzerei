// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;

namespace Setzerei.Core.Library;

/// <summary>Zählweise der Revisionen.</summary>
public enum RevisionNumbering
{
    /// <summary>Haupt- und Nebennummer: <c>1.0</c>, <c>1.1</c>; die Veröffentlichung hebt auf die nächste Hauptnummer.</summary>
    MajorMinor,

    /// <summary>Nur Hauptnummern: <c>1.0</c>, <c>2.0</c>.</summary>
    MajorOnly,
}

/// <summary>Einstellungen der Ablage (<c>library.general</c>).</summary>
public sealed record LibrarySettings
{
    /// <summary>Jedes Speichern legt eine Revision an. Aus: Die neueste wird ersetzt; ältere Revisionen und Ordner mit Freigabeablauf bleiben davon unberührt.</summary>
    public bool Versioning { get; init; } = true;

    /// <summary>Zählweise.</summary>
    public RevisionNumbering Numbering { get; init; } = RevisionNumbering.MajorMinor;

    /// <summary>Einchecken und neue Revisionen verlangen einen Kommentar.</summary>
    public bool CommentRequired { get; init; }

    /// <summary>Größte Datei in MB; die Grenze der Anfragen des Servers gilt zusätzlich.</summary>
    public int MaxFileMegabytes { get; init; } = 50;

    /// <summary>Angenommene Dateiendungen mit Punkt.</summary>
    public IReadOnlyList<string> Extensions { get; init; } =
    [
        ".plakette", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg", ".ttf", ".otf", ".ttc", ".csv", ".tsv", ".txt", ".xlsx", ".dbf", ".db", ".sqlite", ".json", ".xml", ".pdf", ".zpl", ".md",
    ];

    /// <summary>Tage im Papierkorb, bevor er sich leert; 0 = nie von selbst.</summary>
    public int TrashDays { get; init; }

    /// <summary>So viele unveröffentlichte Revisionen je Datei bleiben beim Aufräumen; 0 = alle.</summary>
    public int KeepDrafts { get; init; }

    /// <summary>So viele Tage bleiben Entwürfe auch über <see cref="KeepDrafts"/> hinaus.</summary>
    public int DraftDays { get; init; } = 30;
}

/// <summary>Schriften für das Rechnen auf dem Server (<c>library.fonts</c>).</summary>
public sealed partial record LibraryFontSettings
{
    /// <summary>Pfad des Ordners mit den Schriften, z. B. <c>Schriften</c>; leer = keiner.</summary>
    public string? Folder { get; init; }

    /// <summary>Ersatz für fehlende Schriften, je Eintrag <c>Familie = Ersatz</c>.</summary>
    public IReadOnlyList<string> Substitutions { get; init; } = [];

    /// <summary>Ein Eintrag als Paar oder <c>null</c>.</summary>
    internal static (string Family, string Replacement)? Parse(string line)
    {
        var match = Pattern().Match(line);
        return match.Success ? (match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim()) : null;
    }

    [GeneratedRegex(@"^\s*([^=]{1,100}?)\s*=\s*([^=]{1,100}?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
