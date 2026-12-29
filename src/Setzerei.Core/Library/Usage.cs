// SPDX-License-Identifier: MIT
using System.Text.Json.Serialization;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Was verwendet wird.</summary>
public enum UsageKind
{
    /// <summary>Datei der Ablage.</summary>
    File,

    /// <summary>Ordner der Ablage.</summary>
    Folder,

    /// <summary>Drucker oder Verbund.</summary>
    Printer,

    /// <summary>Datenverbindung.</summary>
    Connection,

    /// <summary>Ersetzungstabelle.</summary>
    Replacement,
}

/// <summary>Eintrag, nach dessen Verwendung gefragt wird.</summary>
/// <param name="Kind">Art.</param>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name; bei Dateien und Ordnern der Pfad.</param>
public sealed record UsageSubject(UsageKind Kind, string Id, string Name)
{
    /// <summary>Ordner der Datei bzw. Gruppe des Druckers und alles darüber, von unten nach oben.</summary>
    public IReadOnlyList<string> Within { get; init; } = [];

    /// <summary>Ein Verweis meint diesen Eintrag: über die Kennung oder über den Namen, bei Vorlagen auch ohne Endung.</summary>
    /// <param name="reference">Kennung, Name oder Pfad.</param>
    public UsageVia? Matches(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        if (reference == Id) return UsageVia.Direct;
        var key = NameKey.Of(Kind == UsageKind.File ? reference.Replace('\\', '/').Trim('/') : reference);
        return key == NameKey.Of(Name) || (Kind == UsageKind.File && key + LibraryNames.TemplateExtension == NameKey.Of(Name)) ? UsageVia.Name : null;
    }
}

/// <summary>Worüber etwas verwendet wird; je weiter vorn, desto enger.</summary>
public enum UsageVia
{
    /// <summary>Ausgewählt; Umbenennen und Verschieben ändern nichts.</summary>
    Direct,

    /// <summary>Über den Namen oder Pfad genannt; nach dem Umbenennen oder Verschieben passt der Verweis nicht mehr.</summary>
    Name,

    /// <summary>Über einen Ordner oder eine Druckergruppe.</summary>
    Group,

    /// <summary>Über eine Vorlage, die es verwendet.</summary>
    Template,
}

/// <summary>Stelle außerhalb der Ablage, die etwas verwendet.</summary>
/// <param name="Kind"><c>webApp</c>, <c>station</c>, <c>automation</c>, <c>connection</c>, <c>syncSource</c>, <c>syncPartner</c>.</param>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="Via">Worüber.</param>
public sealed record UsagePlace(string Kind, string Id, string Name, UsageVia Via)
{
    /// <summary>Nur wer dieses Recht hat, erfährt den Namen; ohne Angabe niemand.</summary>
    [JsonIgnore]
    public string Permission { get; init; } = "";
}

/// <summary>Ein Modul, das auf Vorlagen, Drucker oder Daten verweist. Gefragt für „Verwendet in“ und vor dem Löschen oder Umbenennen.</summary>
public interface IUsageSource
{
    /// <summary>Stellen, die einen der Einträge verwenden. Ohne Rechteprüfung; dieselbe Stelle darf mehrmals vorkommen.</summary>
    /// <param name="subjects">Einträge.</param>
    /// <param name="ct">Abbruch.</param>
    Task<IReadOnlyList<UsagePlace>> OfAsync(IReadOnlyList<UsageSubject> subjects, CancellationToken ct = default);
}

/// <summary>Wo etwas verwendet wird.</summary>
/// <param name="Total">Alle Stellen, auch die, von denen der Handelnde nichts wissen darf.</param>
/// <param name="Files">Dateien der Ablage, die er sehen darf (gekürzt).</param>
/// <param name="Places">Web-Anwendungen, Arbeitsplätze, Automatiken, Verbindungen und Abgleiche, die er sehen darf (gekürzt).</param>
public sealed record UsageInfo(long Total, IReadOnlyList<LibraryFileRef> Files, IReadOnlyList<UsagePlace> Places);

/// <summary>Sammelt Verwendungen aus Ablage und allen Modulen.</summary>
internal sealed class UsageService(Db db, LibraryTrees trees, IEnumerable<IUsageSource> sources, ILibraryUsage library)
{
    private const int MaxShown = 50;
    private readonly IReadOnlyList<IUsageSource> _sources = [.. sources];

    /// <summary>Verwendung von Dateien und Ordnern samt allem darunter.</summary>
    public async Task<UsageInfo> OfLibraryAsync(IAccess access, IReadOnlyList<string> fileIds, IReadOnlyList<string> folderIds, CancellationToken ct = default)
    {
        var subjects = await db.ReadAsync(async r =>
        {
            foreach (var id in fileIds) await FileReader.LoadAsync(r, access, id);
            var tree = await trees.GetAsync(r);
            var folders = new Dictionary<string, FolderNode>(StringComparer.Ordinal);
            foreach (var id in folderIds)
            {
                if (tree.Find(id) is null) throw CommonErrors.NotFound.Error();
                access.RequireFolder(id, FolderRight.See);
                foreach (var node in tree.Down(id)) folders[node.Id] = node;
            }
            var files = await r.QueryAsync<FileRow>("SELECT * FROM library_files WHERE trash_id IS NULL AND (id {IN ids} OR folder_id {IN within})", new { ids = JsonList.Of(fileIds), within = JsonList.Of(folders.Keys) });
            return (IReadOnlyList<UsageSubject>)
            [
                .. folders.Values.Select(f => new UsageSubject(UsageKind.Folder, f.Id, tree.PathOf(f.Id))),
                .. files.Select(f => new UsageSubject(UsageKind.File, f.Id, tree.PathOf(f.FolderId, f.Name)) { Within = [.. tree.Up(f.FolderId).Select(n => n.Id)] }),
            ];
        }, ct);
        return Info(access, [], await PlacesAsync(subjects, ct));
    }

    /// <summary>Verwendung anderer Einträge.</summary>
    /// <param name="access">Handelnder.</param>
    /// <param name="subjects">Einträge; leer, wenn sie nur in Vorlagen vorkommen können.</param>
    /// <param name="reference">Art des Verweises in Vorlagen, wie in <see cref="ILibraryUsage.OfAsync"/>; <c>null</c>, wenn Vorlagen nicht darauf verweisen.</param>
    /// <param name="names">Namen, nach denen Vorlagen durchsucht werden.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<UsageInfo> OfAsync(IAccess access, IReadOnlyList<UsageSubject> subjects, string? reference, IReadOnlyList<string> names, CancellationToken ct = default)
    {
        var files = reference is null || names.Count == 0 ? [] : await library.OfAsync(reference, names, ct);
        // Fällt eine Verbindung oder Variable weg, trifft das auch, was die Vorlagen druckt, die sie verwenden.
        var through = files.Count == 0 ? [] : await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            return files.Select(f => new UsageSubject(UsageKind.File, f.Id, f.Path) { Within = [.. tree.Up(f.FolderId).Select(n => n.Id)] }).ToList();
        }, ct);
        var direct = subjects.Count == 0 ? [] : await PlacesAsync(subjects, ct);
        var indirect = through.Count == 0 ? [] : (await PlacesAsync(through, ct)).Select(p => p with { Via = UsageVia.Template });
        return Info(access, files, [.. direct, .. indirect]);
    }

    private async Task<IReadOnlyList<UsagePlace>> PlacesAsync(IReadOnlyList<UsageSubject> subjects, CancellationToken ct)
    {
        var places = new List<UsagePlace>();
        if (subjects.Count > 0) foreach (var source in _sources) places.AddRange(await source.OfAsync(subjects, ct));
        return places;
    }

    private static UsageInfo Info(IAccess access, IReadOnlyList<LibraryFileRef> files, IReadOnlyList<UsagePlace> found)
    {
        var places = found.GroupBy(p => (p.Kind, p.Id)).Select(g => g.MinBy(p => p.Via)!).ToList();
        return new UsageInfo(files.Count + places.Count,
            [.. files.Where(f => access.HasFolder(f.FolderId, FolderRight.See)).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Take(MaxShown)],
            [.. places.Where(p => access.Has(p.Permission)).OrderBy(p => p.Kind, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Take(MaxShown)]);
    }
}
