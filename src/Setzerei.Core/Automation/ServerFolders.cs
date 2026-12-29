// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Automation;

/// <summary>
/// Ordner auf dem Server. Automatiken kommen nur unter die Ordner, die der Verwalter eingetragen hat: Der Weg wird zerlegt und geprüft, und eine
/// Verknüpfung, die hinausführt, zählt wie ein fremder Ordner.
/// </summary>
internal static class ServerFolders
{
    /// <summary>Gleiche Wege haben gleiche Schreibweise.</summary>
    public static StringComparison Comparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Taugt als eingetragener Ordner: vollständiger Pfad, nicht das ganze Laufwerk.</summary>
    public static bool IsRoot(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path.Trim()) && !path.Contains('\0') && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()))) is not null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Unterordner oder Dateiname ohne Wege nach oben und ohne Zeichen, die ein System nicht kennt.</summary>
    public static bool IsRelative(string path) => path.Length <= 400 && !Path.IsPathRooted(path) && path.Split('/', '\\').All(p => (p.Length > 0 || path.Length == 0) && IsName(p, allowEmpty: path.Length == 0));

    /// <summary>Einzelner Name.</summary>
    public static bool IsName(string name, bool allowEmpty = false) =>
        (allowEmpty && name.Length == 0) || (name.Length is > 0 and <= 200 && name is not ("." or "..") && name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 && !name.Any(char.IsControl) && !name.EndsWith('.') && !name.EndsWith(' '));

    /// <summary>Vollständiger Weg unter einem eingetragenen Ordner, sonst SET-6112.</summary>
    public static string Resolve(IReadOnlyList<string> allowed, string root, string relative)
    {
        var entry = allowed.FirstOrDefault(a => Same(a, root)) ?? throw AutomationErrors.FolderNotAllowed.With(("path", root));
        if (!IsRelative(relative)) throw AutomationErrors.FolderNotAllowed.With(("path", relative));
        var full = Path.GetFullPath(entry.Trim());
        var path = relative.Length == 0 ? full : Path.GetFullPath(relative.Replace('\\', '/'), full);
        return IsInside(full, path) ? path : throw AutomationErrors.FolderNotAllowed.With(("path", relative));
    }

    /// <summary>Der Ordner und alles darüber bis zum eingetragenen führt nicht über eine Verknüpfung hinaus.</summary>
    public static void RequireNoEscape(string root, string path)
    {
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var at = new DirectoryInfo(path); at is not null && at.FullName.Length > top.Length; at = at.Parent)
        {
            if (at.Exists && at.LinkTarget is not null && (at.ResolveLinkTarget(returnFinalTarget: true)?.FullName is not { } target || !IsInside(top, target))) throw AutomationErrors.FolderNotAllowed.With(("path", at.FullName));
        }
    }

    /// <summary>Ein Ordner, den nur der Server selbst anlegt, darf gar keine Verknüpfung sein.</summary>
    public static void RequireNoLink(string path)
    {
        if (new DirectoryInfo(path).LinkTarget is not null) throw AutomationErrors.FolderNotAllowed.With(("path", path));
    }

    /// <summary>Der Weg liegt unter dem eingetragenen Ordner oder ist er selbst.</summary>
    public static bool Contains(string root, string path) => IsRoot(root) && IsInside(Path.GetFullPath(root.Trim()), Path.GetFullPath(path));

    /// <summary>Gleicher Ordner.</summary>
    public static bool Same(string a, string b)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(a.Trim())).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b.Trim())), Comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsInside(string root, string path)
    {
        var top = Path.TrimEndingDirectorySeparator(root);
        return path.Equals(top, Comparison) || path.StartsWith(top + Path.DirectorySeparatorChar, Comparison) || (Path.EndsInDirectorySeparator(root) && path.StartsWith(root, Comparison));
    }

    /// <summary>Dateiname passt zu einem der mit <c>;</c> getrennten Muster.</summary>
    public static bool Matches(string pattern, string name) =>
        Patterns(pattern).Any(p => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p == "*.*" ? "*" : p, name));

    /// <summary>Einzelne Muster.</summary>
    public static IReadOnlyList<string> Patterns(string pattern) => pattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Zwei Muster können dieselbe Datei meinen. Sicher getrennt sind nur Muster mit verschiedenen Endungen ohne Platzhalter; im Zweifel gilt ja.
    /// </summary>
    public static bool Overlap(string a, string b) => Patterns(a).Any(x => Patterns(b).Any(y => Extension(x) is not { } e || Extension(y) is not { } f || e.Equals(f, StringComparison.OrdinalIgnoreCase)));

    private static string? Extension(string pattern)
    {
        var dot = pattern.LastIndexOf('.');
        var extension = dot < 0 ? null : pattern[dot..];
        return extension is null || extension.IndexOfAny(['*', '?']) >= 0 ? null : extension;
    }

    /// <summary>Macht aus eingesetzten Werten einen brauchbaren Dateinamen.</summary>
    public static string SafeName(string name)
    {
        var clean = new string([.. name.Trim().Select(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c)]).TrimEnd('.', ' ');
        if (clean.Length > 150) clean = clean[..150];
        return clean.Length == 0 || clean is "." or ".." ? "_" : clean;
    }
}
