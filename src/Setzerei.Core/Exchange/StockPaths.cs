// SPDX-License-Identifier: MIT
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Setzerei.Core.Library;

namespace Setzerei.Core.Exchange;

/// <summary>Ergebnis der Pfade einer Vorlage.</summary>
/// <param name="Content">Inhalt, geändert nur, wenn sich ein Pfad ändert.</param>
/// <param name="Changes">Angepasste Pfade.</param>
/// <param name="Unknown">Pfade, zu denen der Bestand nichts Passendes hat.</param>
/// <param name="Ambiguous">Pfade, zu denen mehrere Dateien passen.</param>
internal sealed record StockTemplate(byte[] Content, IReadOnlyList<PathChange> Changes, IReadOnlyList<string> Unknown, IReadOnlyList<string> Ambiguous);

/// <summary>
/// Dateien und Ordner eines Bestands. Vorlagen vom Arbeitsplatz nennen Bilder oft mit vollständigem Pfad; in der Ablage gelten Pfade ab dem
/// Ordner der Vorlage. Gesucht wird die Datei, deren Pfad von hinten am weitesten übereinstimmt.
/// </summary>
internal sealed class StockPaths
{
    private readonly HashSet<string> _files;
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal) { "" };
    private readonly ILookup<string, string> _filesByName;
    private readonly ILookup<string, string> _foldersByName;
    private readonly Dictionary<string, string> _shown = new(StringComparer.Ordinal) { [""] = "" };
    private readonly IReadOnlyList<string> _preferred;

    /// <param name="files">Pfade der Dateien ab dem Bestand.</param>
    /// <param name="preferred">Ordner aus den Einstellungen von Plakette, in denen es zuerst sucht (vollständige Pfade vom Arbeitsplatz).</param>
    public StockPaths(IEnumerable<string> files, IEnumerable<string> preferred)
    {
        _files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var key = NameKey.Of(file);
            _files.Add(key);
            _shown.TryAdd(key, file);
            for (var at = FolderOf(file); at.Length > 0; at = FolderOf(at))
            {
                _folders.Add(NameKey.Of(at));
                _shown.TryAdd(NameKey.Of(at), at);
            }
        }
        _filesByName = _files.ToLookup(NameOf, StringComparer.Ordinal);
        _foldersByName = _folders.Where(f => f.Length > 0).ToLookup(NameOf, StringComparer.Ordinal);
        _preferred = [.. preferred.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Best(Segments(p), _foldersByName, null, out _)).OfType<string>()];
    }

    /// <summary>Alle Ordner, Eltern vor Kindern.</summary>
    public IEnumerable<string> Folders => _folders.Where(f => f.Length > 0).OrderBy(f => f.Count(c => c == '/')).ThenBy(f => f, StringComparer.Ordinal).Select(f => _shown[f]);

    /// <summary>Es gibt diese Datei im Bestand.</summary>
    public bool Has(string path) => _files.Contains(NameKey.Of(path));

    /// <summary>Stellt die Pfade einer Vorlage auf die Ablage um. Wirft nicht: Was sich nicht lesen lässt, bleibt, wie es ist.</summary>
    /// <param name="content">Vorlage.</param>
    /// <param name="folder">Ordner der Vorlage im Bestand.</param>
    public StockTemplate Rewrite(byte[] content, string folder)
    {
        LabelDocument document;
        try
        {
            document = LabelFile.Deserialize(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content));
        }
        catch (Exception ex) when (ex is LabelFileException or DecoderFallbackException or ArgumentException)
        {
            return new StockTemplate(content, [], [], []); // die Prüfung meldet es
        }
        var work = new Work(this, NameKey.Of(folder));
        foreach (var label in (document.Labels ?? []).OfType<LabelDefinition>())
        {
            foreach (var image in ItemTree.All(label).Select(l => l.Item).OfType<ImageItem>())
            {
                if (image.Path is not { } path || path.Trim().Length == 0 || !string.IsNullOrWhiteSpace(image.ImageBase64) || image.AssetId is not null) continue;
                image.Path = work.Template(path);
            }
            if (label.Setup?.Background is { ImagePath: { Length: > 0 } background } setup && string.IsNullOrWhiteSpace(setup.ImageBase64) && setup.AssetId is null) setup.ImagePath = work.Plain(background);
            foreach (var link in (label.Functions ?? []).OfType<FileLinkFunction>()) if (!string.IsNullOrWhiteSpace(link.FileName)) link.FileName = work.Template(link.FileName);
            foreach (var database in label.Databases ?? [])
            {
                if (database is { SavedSource: null, Connection.FilePath: { Length: > 0 } file } && database.Kind is DatabaseKind.Csv or DatabaseKind.Excel or DatabaseKind.Sqlite or DatabaseKind.Dbase) database.Connection.FilePath = work.Plain(file);
            }
        }
        return new StockTemplate(work.Changes.Count == 0 ? content : Encoding.UTF8.GetBytes(LabelFile.Serialize(document)), [.. work.Changes.Values], [.. work.Unknown], [.. work.Ambiguous]);
    }

    private static string FolderOf(string path) => path.LastIndexOf('/') is var i and > 0 ? path[..i] : "";

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Vergleichbare Teile eines Pfades ohne Laufwerk und Rechner; <c>..</c> und Leeres entfallen.</summary>
    private static List<string> Segments(string path) =>
        [.. path.Split('/', '\\').Select(p => NameKey.Of(p)).Where(p => p.Length > 0 && p is not ("." or "..") && !p.EndsWith(':'))];

    /// <summary>Gleich viele Teile von hinten zählen; der Beste gewinnt, bei Gleichstand einer im bevorzugten Ordner.</summary>
    private string? Best(List<string> wanted, ILookup<string, string> byName, string? folder, out bool ambiguous)
    {
        ambiguous = false;
        if (wanted.Count == 0) return null;
        var scored = byName[wanted[^1]].Select(c => (Path: c, Score: Score(c))).ToList();
        if (scored.Count == 0) return null;
        var top = scored.Max(c => c.Score);
        var best = scored.Where(c => c.Score == top).Select(c => c.Path).ToList();
        if (best.Count > 1 && folder is not null && best.Where(b => FolderOf(b) == folder).ToList() is [var near]) return near;
        if (best.Count > 1 && _preferred is { Count: > 0 } && best.Where(b => _preferred.Any(p => FolderOf(b) == p || b.StartsWith(p + "/", StringComparison.Ordinal))).ToList() is [var known]) return known;
        ambiguous = best.Count > 1;
        return ambiguous ? null : best[0];

        int Score(string candidate)
        {
            var parts = candidate.Split('/');
            var equal = 0;
            while (equal < parts.Length && equal < wanted.Count && parts[^(equal + 1)] == wanted[^(equal + 1)]) equal++;
            return equal;
        }
    }

    /// <summary>Weg vom Ordner der Vorlage zum Ziel.</summary>
    private string Relative(string folder, string target)
    {
        var from = folder.Length == 0 ? [] : folder.Split('/');
        var to = target.Split('/');
        var shown = _shown[target].Split('/');
        var same = 0;
        while (same < from.Length && same < to.Length - 1 && from[same] == to[same]) same++;
        return string.Concat(Enumerable.Repeat("../", from.Length - same)) + string.Join('/', shown[same..]);
    }

    private sealed class Work(StockPaths stock, string folder)
    {
        public Dictionary<string, PathChange> Changes { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Unknown { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Ambiguous { get; } = new(StringComparer.Ordinal);

        /// <summary>Pfad ohne Platzhalter.</summary>
        public string Plain(string path)
        {
            var text = path.Trim();
            if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return path;
            var absolute = IsAbsolute(text);
            if (!absolute && (Resolve(text) is not { } own || stock._files.Contains(own))) return path;
            var wanted = Segments(text.Contains("://", StringComparison.Ordinal) ? text.Split('?', '#')[0] : text);
            if (stock.Best(wanted, stock._filesByName, folder, out var ambiguous) is { } found)
            {
                return Change(path, stock.Relative(folder, found), wanted.Count > 1 && found.Contains('/') && NameOf(FolderOf(found)) == wanted[^2]);
            }
            (ambiguous ? Ambiguous : Unknown).Add(path);
            // Ein Pfad ins Dateisystem des Arbeitsplatzes sagt hier nichts mehr; der Name genügt, um die Datei später dazuzulegen.
            return absolute ? Change(path, NameOfOriginal(text), certain: true) : path;
        }

        /// <summary>Pfad mit Platzhaltern: Fest ist nur der Ordner davor.</summary>
        public string Template(string path)
        {
            var template = Plakette.Core.Data.Template.Parse(path);
            if (!template.IsValid) return path;
            if (!template.HasPlaceholders)
            {
                var plain = template.Render(new Dictionary<string, string>());
                var changed = Plain(plain);
                return changed == plain ? path : Plakette.Core.Data.Template.Escape(changed);
            }
            var start = template.Parts is [{ IsPlaceholder: false } first, ..] ? first.Text : "";
            if (start.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return path;
            var cut = start.LastIndexOfAny(['/', '\\']) + 1;
            var (directory, rest) = (start[..cut], start[cut..]);
            var absolute = IsAbsolute(start.TrimStart());
            if (!absolute && (cut == 0 || Resolve(directory) is not { } own || stock._folders.Contains(own))) return path;
            var tail = Plakette.Core.Data.Template.Escape(rest.Contains(':') ? "" : rest) + string.Concat(template.Parts.Skip(1).Select(p => p.IsPlaceholder ? Plakette.Core.Data.Template.Placeholder(p.Text) : Plakette.Core.Data.Template.Escape(p.Text)));
            if (stock.Best(Segments(directory), stock._foldersByName, null, out var ambiguous) is { } found)
            {
                var relative = found == folder ? "" : folder.StartsWith(found + "/", StringComparison.Ordinal) ? string.Concat(Enumerable.Repeat("../", folder[found.Length..].Count(c => c == '/'))) : stock.Relative(folder, found) + "/";
                return Change(path, Plakette.Core.Data.Template.Escape(relative) + tail, certain: true);
            }
            (ambiguous ? Ambiguous : Unknown).Add(path);
            return absolute ? Change(path, tail, certain: true) : path;
        }

        private string Change(string from, string to, bool certain)
        {
            if (from == to) return from;
            Changes.TryAdd(from, new PathChange(from, to, certain));
            return to;
        }

        /// <summary>Pfad ab dem Bestand oder <c>null</c>, wenn er hinausführt.</summary>
        private string? Resolve(string path)
        {
            var parts = folder.Length == 0 ? [] : folder.Split('/').ToList();
            foreach (var part in path.Split('/', '\\').Select(NameKey.Of))
            {
                if (part is "" or ".") continue;
                if (part != "..") parts.Add(part);
                else if (parts.Count == 0) return "\0"; // führt hinaus, muss also gesucht werden
                else parts.RemoveAt(parts.Count - 1);
            }
            return string.Join('/', parts);
        }

        private static bool IsAbsolute(string path) => path.Length > 0 && (path[0] is '/' or '\\' or '~' || path.Contains(':'));

        private static string NameOfOriginal(string path)
        {
            var name = (path.Contains("://", StringComparison.Ordinal) ? path.Split('?', '#')[0] : path).Split('/', '\\', ':').LastOrDefault(p => p.Trim().Length > 0)?.Trim() ?? "";
            return name.Length == 0 ? "?" : name;
        }
    }
}
