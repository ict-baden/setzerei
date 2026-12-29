// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core.Data;

namespace Setzerei.Core.Library;

/// <summary>Zeile aus <c>library_files</c>.</summary>
internal class FileRow
{
    public string Id { get; set; } = "";
    public string? FolderId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Description { get; set; }
    public string LatestId { get; set; } = "";
    public string? PublishedId { get; set; }
    public bool Retired { get; set; }
    public string? TrashId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }

    public LibraryFileKind FileKind => EnumText.Parse<LibraryFileKind>(Kind);
}

/// <summary>Datei mit neuester und veröffentlichter Revision und Sperre.</summary>
internal sealed class FileView : FileRow
{
    public const string Columns = """
        f.*, l.major AS latest_major, l.minor AS latest_minor, l.size AS latest_size, l.content_sha256 AS latest_content, l.issues AS latest_issues,
        p.major AS published_major, p.minor AS published_minor, p.size AS published_size, p.content_sha256 AS published_content, p.issues AS published_issues,
        p.published_at AS published_time, p.published_by AS published_name,
        l.created_at AS latest_created, p.created_at AS published_created,
        c.owner_id AS lock_id, c.owner AS lock_owner, c.since AS lock_since, c.saved_at AS lock_saved, c.content_sha256 AS lock_content, c.size AS lock_size,
        (SELECT x.width FROM library_contents x WHERE x.content_sha256 = l.content_sha256) AS latest_width, (SELECT x.height FROM library_contents x WHERE x.content_sha256 = l.content_sha256) AS latest_height,
        (SELECT x.width FROM library_contents x WHERE x.content_sha256 = p.content_sha256) AS published_width, (SELECT x.height FROM library_contents x WHERE x.content_sha256 = p.content_sha256) AS published_height
        """;

    public const string From = """
        library_files f JOIN library_revisions l ON l.id = f.latest_id LEFT JOIN library_revisions p ON p.id = f.published_id LEFT JOIN library_checkouts c ON c.file_id = f.id
        """;

    public int LatestMajor { get; set; }
    public int LatestMinor { get; set; }
    public long LatestSize { get; set; }
    public string LatestContent { get; set; } = "";
    public string LatestIssues { get; set; } = "[]";
    public double? LatestWidth { get; set; }
    public double? LatestHeight { get; set; }
    public int? PublishedMajor { get; set; }
    public int? PublishedMinor { get; set; }
    public long? PublishedSize { get; set; }
    public string? PublishedContent { get; set; }
    public string? PublishedIssues { get; set; }
    public double? PublishedWidth { get; set; }
    public double? PublishedHeight { get; set; }
    public DateTimeOffset? PublishedTime { get; set; }
    public string? PublishedName { get; set; }
    public string? LockId { get; set; }
    public string? LockOwner { get; set; }
    public DateTimeOffset? LockSince { get; set; }
    public DateTimeOffset? LockSaved { get; set; }
    public string? LockContent { get; set; }
    public long? LockSize { get; set; }
    public DateTimeOffset LatestCreated { get; set; }
    public DateTimeOffset? PublishedCreated { get; set; }

    public string LatestNumber => RevisionRow.Format(LatestMajor, LatestMinor);

    public string? PublishedNumber => PublishedMajor is { } major ? RevisionRow.Format(major, PublishedMinor ?? 0) : null;
}

/// <summary>Zeile aus <c>library_revisions</c>.</summary>
internal sealed class RevisionRow
{
    public string Id { get; set; } = "";
    public string FileId { get; set; } = "";
    public int Position { get; set; }
    public int Major { get; set; }
    public int Minor { get; set; }
    public string ContentSha256 { get; set; } = "";
    public long Size { get; set; }
    public string? TemplateHash { get; set; }
    public string Issues { get; set; } = "[]";
    public string? Comment { get; set; }
    public string Origin { get; set; } = "";
    public string? Source { get; set; }
    public bool Transient { get; set; }
    public DateTimeOffset? MergedSince { get; set; }
    public int Saves { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset? PublishedAt { get; set; }
    public string? PublishedBy { get; set; }

    public string Number => Format(Major, Minor);

    public static string Format(int major, int minor) => string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}");

    /// <summary>Liest <c>1.3</c> oder <c>3</c> (= <c>3.0</c>).</summary>
    public static bool TryParse(string text, out int major, out int minor)
    {
        minor = 0;
        var dot = text.IndexOf('.');
        return int.TryParse(dot < 0 ? text : text[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out major)
            && (dot < 0 || int.TryParse(text[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out minor));
    }
}

/// <summary>Zeile aus <c>library_checkouts</c>.</summary>
internal sealed class CheckoutRow
{
    public string FileId { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public string Owner { get; set; } = "";
    public DateTimeOffset Since { get; set; }
    public string? ContentSha256 { get; set; }
    public long? Size { get; set; }
    public string? TemplateHash { get; set; }
    public string? Issues { get; set; }
    public DateTimeOffset? SavedAt { get; set; }
}

/// <summary>Dateinamen und Arten.</summary>
internal static class LibraryNames
{
    public const int MaxName = 150;

    /// <summary>Endung der Vorlagen.</summary>
    public const string TemplateExtension = ".plakette";

    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static LibraryFileKind KindOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        TemplateExtension => LibraryFileKind.Template,
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" or ".tif" or ".tiff" or ".pcx" => LibraryFileKind.Image,
        ".ttf" or ".otf" or ".ttc" => LibraryFileKind.Font,
        ".csv" or ".tsv" or ".txt" or ".xlsx" or ".dbf" or ".db" or ".sqlite" or ".json" or ".xml" => LibraryFileKind.Data,
        _ => LibraryFileKind.Other,
    };

    /// <summary>
    /// Prüft einen Datei- oder Ordnernamen. Erlaubt ist nur, was sich auch unter Windows und in einem ZIP ablegen lässt; so bleibt jeder Pfad
    /// der Ablage beim Herunterladen gültig.
    /// </summary>
    public static string Check(Validation validation, string field, string? name)
    {
        var text = validation.Required(field, name, MaxName);
        if (text.Length == 0) return text;
        if (text is "." or ".." || text.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || text.EndsWith('.') || text.Any(char.IsControl)
            || Devices.Contains(text.Split('.')[0].TrimEnd())) validation.Add(field, "library.nameInvalid");
        return text;
    }

    /// <summary>Teile eines Pfades; <c>\</c> gilt wie <c>/</c>, leere Teile entfallen.</summary>
    public static string[] Split(string? path) => (path ?? "").Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Freier Name: <c>Name.ext</c>, sonst <c>Name (2).ext</c> usw.</summary>
    public static async Task<string> FreeAsync(string name, bool hasExtension, Func<string, Task<bool>> taken)
    {
        if (!await taken(name)) return name;
        var extension = hasExtension ? Path.GetExtension(name) : "";
        var stem = name[..^extension.Length];
        // Eine vorhandene laufende Nummer zählt weiter statt „(2) (2)“.
        var open = stem.LastIndexOf(" (", StringComparison.Ordinal);
        if (open > 0 && stem.EndsWith(')') && int.TryParse(stem.AsSpan(open + 2, stem.Length - open - 3), NumberStyles.None, CultureInfo.InvariantCulture, out _)) stem = stem[..open];
        for (var number = 2; ; number++)
        {
            var suffix = string.Create(CultureInfo.InvariantCulture, $" ({number})");
            var candidate = stem[..Math.Min(stem.Length, MaxName - suffix.Length - extension.Length)] + suffix + extension;
            if (!await taken(candidate)) return candidate;
        }
    }

    /// <summary>Eindeutigkeit in SQL: Ordner und Dateien eines Ordners teilen sich die Namen, sonst ließe er sich nicht auspacken.</summary>
    public static async Task<bool> IsTakenAsync(DbSession session, string? folderId, string name, string? exceptId = null) =>
        await session.ScalarAsync<long>(
            """
            SELECT (SELECT COUNT(*) FROM library_files WHERE place = @place AND name_key = @key AND id <> @except)
                 + (SELECT COUNT(*) FROM library_folders WHERE place = @place AND name_key = @key AND id <> @except)
            """, new { place = Place(folderId), key = NameKey.Of(name), except = exceptId ?? "" }) > 0;

    /// <summary>Wert der Spalte <c>place</c> für einen lebenden Eintrag.</summary>
    public static string Place(string? folderId) => folderId ?? "";

    /// <summary>Wert der Spalte <c>place</c> im Papierkorb.</summary>
    public static string TrashPlace(string id) => "~" + id;
}
