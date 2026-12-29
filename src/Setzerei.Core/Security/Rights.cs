// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Setzerei.Core.Data;

namespace Setzerei.Core.Security;

/// <summary>Baum für die Vererbung von Rechten.</summary>
internal sealed class Hierarchy
{
    public static readonly Hierarchy Empty = new([]);

    private readonly Dictionary<string, HierarchyNode> _nodes;

    public Hierarchy(IEnumerable<HierarchyNode> nodes) => _nodes = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);

    public IReadOnlyCollection<HierarchyNode> Nodes => _nodes.Values;

    public HierarchyNode? Find(string id) => _nodes.GetValueOrDefault(id);

    /// <summary>Der Knoten und seine Vorfahren, von unten nach oben. Kreise (dürfen nicht vorkommen) enden nach der Knotenzahl.</summary>
    public IEnumerable<HierarchyNode> PathUp(string id)
    {
        var node = Find(id);
        for (var steps = 0; node is not null && steps <= _nodes.Count; steps++)
        {
            yield return node;
            node = node.ParentId is null ? null : Find(node.ParentId);
        }
    }
}

/// <summary>Rechte einer Rolle an einem Baum: Vorgabe und Ausnahmen. Eine Ausnahme ersetzt den geerbten Satz, auch „keine“ (0).</summary>
internal sealed record TreeRights(int Default, IReadOnlyDictionary<string, int> Overrides)
{
    public static readonly TreeRights None = new(0, new Dictionary<string, int>());

    public int At(Hierarchy tree, string? id)
    {
        if (id is null) return Default;
        foreach (var node in tree.PathUp(id))
        {
            if (Overrides.TryGetValue(node.Id, out var mask)) return mask;
        }
        return Default;
    }
}

/// <summary>Eine wirksame Rolle.</summary>
internal sealed record RoleRights(string Id, string Name, bool IsAdministrator, IReadOnlySet<string> Permissions, TreeRights Folders, TreeRights Printers);

/// <summary>
/// Wirksame Rechte eines Kontos: Vererbung zuerst je Rolle, danach Vereinigung über die Rollen. Unveränderlich, gilt für einen Stand der Datenbank.
/// </summary>
internal sealed class EffectiveRights(IReadOnlyList<RoleRights> roles, IReadOnlyList<string> groupIds, Hierarchy folders, Hierarchy printerGroups, bool forProgram = false)
{
    private readonly bool _everything = roles.Any(r => r.IsAdministrator);
    private readonly HashSet<string> _permissions = [.. roles.SelectMany(r => r.Permissions)];
    private readonly ConcurrentDictionary<string, int> _folderMasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _printerMasks = new(StringComparer.Ordinal);
    private HashSet<string>? _passages;
    private EffectiveRights? _forProgram;
    private EffectiveRights? _limited;

    public static readonly EffectiveRights None = new([], [], Hierarchy.Empty, Hierarchy.Empty);

    public IReadOnlyList<RoleRights> Roles => roles;

    public IReadOnlyList<string> GroupIds => groupIds;

    public Hierarchy FolderTree => folders;

    public Hierarchy PrinterTree => printerGroups;

    public bool IsAdministrator => _everything && !forProgram;

    public bool Has(string permission) => (_everything || _permissions.Contains(permission)) && !(forProgram && Permissions.Find(permission) is not { Elevated: false });

    /// <summary>
    /// Dieselben Rechte für ein angemeldetes Programm: alles für die tägliche Arbeit, aber nichts, womit sich Konten, Rechte oder der Server
    /// verändern lassen. Ein Schlüssel auf einem Arbeitsplatz soll nicht der Schlüssel zum ganzen Server sein.
    /// </summary>
    public EffectiveRights ForProgram() => _forProgram ??= new EffectiveRights(roles, groupIds, folders, printerGroups, forProgram: true);

    /// <summary>
    /// Rechte einer beschränkten Sitzung (<see cref="SessionLimit"/>): keine. Rollen und Gruppen bleiben bekannt, weil sich danach richtet, welche
    /// Anwendungen jemand öffnen darf; was dort erlaubt ist, bestimmt allein die Anwendung.
    /// </summary>
    public EffectiveRights Limited() => _limited ??= new EffectiveRights(
        [.. roles.Select(r => r with { IsAdministrator = false, Permissions = new HashSet<string>(), Folders = TreeRights.None, Printers = TreeRights.None })], groupIds, folders, printerGroups) { IsLimited = true };

    /// <summary>Gehört zu einer beschränkten Sitzung.</summary>
    public bool IsLimited { get; private init; }

    public IReadOnlyList<string> PermissionList() => [.. Permissions.All.Select(p => p.Key).Where(Has)];

    public int FolderMask(string? id) => Mask(id, folders, _folderMasks, r => r.Folders, RightsCatalog.AllFolderRights);

    public int PrinterMask(string? id) => Mask(id, printerGroups, _printerMasks, r => r.Printers, RightsCatalog.AllPrinterRights);

    public RightScope Scope(HierarchyKind kind, int bit)
    {
        if (_everything) return new RightScope(true, true, []);
        var tree = kind == HierarchyKind.Folder ? folders : printerGroups;
        Func<string?, int> mask = kind == HierarchyKind.Folder ? FolderMask : PrinterMask;
        var root = (mask(null) & bit) != 0;
        var ids = tree.Nodes.Where(n => (mask(n.Id) & bit) != 0).Select(n => n.Id).ToList();
        return root && ids.Count == tree.Nodes.Count ? new RightScope(true, true, []) : new RightScope(false, root, ids);
    }

    public IReadOnlyList<RoleScope> FoldersByRole(int bit) => _everything ? [] :
    [
        .. roles.Select(r => new RoleScope(new RightScope(false, (r.Folders.At(folders, null) & bit) != 0, [.. folders.Nodes.Where(n => (r.Folders.At(folders, n.Id) & bit) != 0).Select(n => n.Id)]), [.. r.Folders.Overrides.Keys])),
    ];

    public bool IsPassage(string folderId)
    {
        if (_everything) return false;
        var see = RightsCatalog.Bit(FolderRight.See);
        if (_passages is null)
        {
            var passages = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in folders.Nodes.Where(n => (FolderMask(n.Id) & see) != 0))
            {
                foreach (var parent in folders.PathUp(node.Id).Skip(1))
                {
                    if ((FolderMask(parent.Id) & see) == 0) passages.Add(parent.Id);
                }
            }
            _passages = passages;
        }
        return _passages.Contains(folderId);
    }

    /// <summary>
    /// Diese Rechte umfassen die anderen. Verglichen wird an der Wurzel und an jeder Ausnahme beider Seiten – dazwischen ändert sich nichts.
    /// Liefert, was fehlt (leer = umfasst alles).
    /// </summary>
    public IReadOnlyList<string> Missing(EffectiveRights other)
    {
        if (IsAdministrator) return [];
        if (other.IsAdministrator) return ["administrator"];
        var missing = other._permissions.Where(p => !Has(p)).Order(StringComparer.Ordinal).ToList();
        if (Lacks(folders, r => r.Folders, FolderMask, other.FolderMask, other)) missing.Add("folders");
        if (Lacks(printerGroups, r => r.Printers, PrinterMask, other.PrinterMask, other)) missing.Add("printerGroups");
        return missing;
    }

    private bool Lacks(Hierarchy tree, Func<RoleRights, TreeRights> rights, Func<string?, int> own, Func<string?, int> theirs, EffectiveRights other)
    {
        var points = Roles.Concat(other.Roles).SelectMany(r => rights(r).Overrides.Keys).Where(id => tree.Find(id) is not null).Distinct().Prepend(null);
        return points.Any(id => (theirs(id) & ~own(id)) != 0);
    }

    private int Mask(string? id, Hierarchy tree, ConcurrentDictionary<string, int> cache, Func<RoleRights, TreeRights> rights, int all)
    {
        if (_everything) return all;
        if (id is null) return Union(null);
        return tree.Find(id) is null ? 0 : cache.GetOrAdd(id, Union);

        int Union(string? target) => Roles.Aggregate(0, (mask, role) => mask | rights(role).At(tree, target));
    }
}

/// <summary>Rechte eines Handelnden, siehe <see cref="IAccess"/>.</summary>
internal sealed class Access(Actor actor, EffectiveRights rights, bool system = false, string? programId = null) : IAccess
{
    public Actor Actor => actor;

    /// <summary>Zugang des angemeldeten Programms; <c>null</c> im Browser und bei API-Zugängen.</summary>
    public string? ProgramId => programId;

    public EffectiveRights Rights => rights;

    public bool IsAdministrator => system || rights.IsAdministrator;

    public IReadOnlyList<string> RoleIds { get; } = [.. rights.Roles.Select(r => r.Id)];

    public IReadOnlyList<string> GroupIds => rights.GroupIds;

    public bool Has(string permission) => system || rights.Has(permission);

    // Der Server selbst darf alles, auch an Ordnern, die der zwischengespeicherte Baum noch nicht kennt.
    public bool HasFolder(string? folderId, FolderRight right) => IsAdministrator || (rights.FolderMask(folderId) & RightsCatalog.Bit(right)) != 0;

    public bool HasPrinterGroup(string? groupId, PrinterRight right) => IsAdministrator || (rights.PrinterMask(groupId) & RightsCatalog.Bit(right)) != 0;

    public void Require(string permission)
    {
        if (Has(permission)) return;
        if (actor.Kind == ActorKind.Anonymous) throw SecurityErrors.SignInRequired.Error();
        throw CommonErrors.Forbidden.With(("permission", permission));
    }

    public void RequireFolder(string? folderId, FolderRight right)
    {
        if (HasFolder(folderId, right)) return;
        if (!HasFolder(folderId, FolderRight.See)) throw CommonErrors.NotFound.Error();
        throw CommonErrors.Forbidden.With(("permission", $"folder.{EnumText.Of(right)}"));
    }

    public void RequirePrinterGroup(string? groupId, PrinterRight right)
    {
        if (HasPrinterGroup(groupId, right)) return;
        if (!HasPrinterGroup(groupId, PrinterRight.See)) throw CommonErrors.NotFound.Error();
        throw CommonErrors.Forbidden.With(("permission", $"printer.{EnumText.Of(right)}"));
    }

    public RightScope Folders(FolderRight right) => system ? new RightScope(true, true, []) : rights.Scope(HierarchyKind.Folder, RightsCatalog.Bit(right));

    public IReadOnlyList<RoleScope> FoldersByRole(FolderRight right) => system ? [] : rights.FoldersByRole(RightsCatalog.Bit(right));

    public RightScope PrinterGroups(PrinterRight right) => system ? new RightScope(true, true, []) : rights.Scope(HierarchyKind.PrinterGroup, RightsCatalog.Bit(right));

    public bool IsPassage(string folderId) => !system && rights.IsPassage(folderId);
}

/// <summary>
/// Lädt wirksame Rechte und hält sie je Konto, solange sich weder Konten und Rollen noch die Bäume geändert haben. Der Stand kommt bei
/// jeder Anfrage aus der Datenbank; eine Änderung wirkt deshalb sofort und auf allen Knoten.
/// </summary>
internal sealed class RightsLoader(IEnumerable<IHierarchySource> sources)
{
    /// <summary>Stand aller Tabellen, aus denen Rechte folgen.</summary>
    public const string Stamp = "security.rights";

    private const int MaxEntries = 5000;
    private readonly IReadOnlyList<IHierarchySource> _sources = [.. sources];
    private readonly ConcurrentDictionary<string, (Version Version, EffectiveRights Rights)> _rights = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<HierarchyKind, (long Stamp, Hierarchy Tree)> _trees = new();

    /// <summary>Spalten für Abfragen, die den Stand gleich mitlesen.</summary>
    public const string VersionColumns = $"""
        (SELECT value FROM stamps WHERE name = '{Stamp}') AS rights_stamp,
        (SELECT value FROM stamps WHERE name = '{HierarchyStamps.Folders}') AS folders_stamp,
        (SELECT value FROM stamps WHERE name = '{HierarchyStamps.PrinterGroups}') AS groups_stamp
        """;

    public async Task<Version> VersionAsync(DbSession session) => (await session.FirstAsync<VersionRow>($"SELECT {VersionColumns}"))!.ToVersion();

    public async Task<EffectiveRights> LoadAsync(DbSession session, PrincipalKind kind, string id, Version version)
    {
        var key = $"{kind}:{id}";
        if (_rights.TryGetValue(key, out var cached) && cached.Version == version) return cached.Rights;
        var rights = await LoadFreshAsync(session, kind, id, version);
        if (_rights.Count >= MaxEntries) _rights.Clear();
        _rights[key] = (version, rights);
        return rights;
    }

    /// <summary>Rechte aus dem Stand der laufenden Sitzung, ohne Zwischenspeicher (innerhalb von Transaktionen).</summary>
    public async Task<EffectiveRights> LoadFreshAsync(DbSession session, PrincipalKind kind, string id, Version? version = null)
    {
        var groupIds = kind == PrincipalKind.User
            ? await session.QueryAsync<string>(
                "SELECT m.group_id FROM security_group_members m JOIN security_groups g ON g.id = m.group_id WHERE m.user_id = @id AND g.status = 'active' ORDER BY m.group_id", new { id })
            : [];
        var roleIds = await session.QueryAsync<string>(
            """
            SELECT DISTINCT m.role_id FROM security_role_members m JOIN security_roles r ON r.id = m.role_id
            WHERE r.status = 'active' AND ((m.member_kind = @kind AND m.member_id = @id) OR (m.member_kind = 'group' AND m.member_id {IN groups}))
            """,
            new { kind = EnumText.Of(kind), id, groups = JsonList.Of(groupIds) });
        return new EffectiveRights(await RolesAsync(session, roleIds), groupIds, await TreeAsync(session, HierarchyKind.Folder, version?.Folders), await TreeAsync(session, HierarchyKind.PrinterGroup, version?.PrinterGroups));
    }

    /// <summary>Rechte, die eine Menge von Rollen zusammen gibt.</summary>
    public async Task<EffectiveRights> OfRolesAsync(DbSession session, IReadOnlyCollection<string> roleIds) =>
        new(await RolesAsync(session, roleIds), [], await TreeAsync(session, HierarchyKind.Folder, null), await TreeAsync(session, HierarchyKind.PrinterGroup, null));

    /// <summary>Baum; ohne <paramref name="stamp"/> frisch aus der Sitzung.</summary>
    public async Task<Hierarchy> TreeAsync(DbSession session, HierarchyKind kind, long? stamp)
    {
        var source = _sources.LastOrDefault(s => s.Kind == kind);
        if (source is null) return Hierarchy.Empty;
        if (stamp is not null && _trees.TryGetValue(kind, out var cached) && cached.Stamp == stamp) return cached.Tree;
        var tree = new Hierarchy(await source.LoadAsync(session));
        if (stamp is not null) _trees[kind] = (stamp.Value, tree);
        return tree;
    }

    private static async Task<IReadOnlyList<RoleRights>> RolesAsync(DbSession session, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return [];
        var args = new { ids = JsonList.Of(ids) };
        var roles = await session.QueryAsync<RoleRow>("SELECT id, name, built_in, folder_default, printer_default FROM security_roles WHERE id {IN ids} ORDER BY id", args);
        var permissions = (await session.QueryAsync<PermissionRow>("SELECT role_id, permission FROM security_role_permissions WHERE role_id {IN ids}", args)).ToLookup(p => p.RoleId, p => p.Permission);
        var overrides = (await session.QueryAsync<OverrideRow>("SELECT role_id, target_kind, target_id, rights FROM security_role_overrides WHERE role_id {IN ids}", args)).ToLookup(o => o.RoleId);
        return
        [
            .. roles.Select(r => new RoleRights(r.Id, r.Name, r.BuiltIn == BuiltInRoles.Administrator, permissions[r.Id].ToHashSet(StringComparer.Ordinal),
                new TreeRights(RightsText.Folder(r.FolderDefault), Overrides(r.Id, HierarchyKind.Folder, RightsText.Folder)),
                new TreeRights(RightsText.Printer(r.PrinterDefault), Overrides(r.Id, HierarchyKind.PrinterGroup, RightsText.Printer)))),
        ];

        Dictionary<string, int> Overrides(string roleId, HierarchyKind kind, Func<string, int> parse) =>
            overrides[roleId].Where(o => o.TargetKind == EnumText.Of(kind)).ToDictionary(o => o.TargetId, o => parse(o.Rights), StringComparer.Ordinal);
    }

    /// <summary>Stand der drei Quellen, aus denen Rechte folgen.</summary>
    public readonly record struct Version(long Rights, long Folders, long PrinterGroups);

    internal class VersionRow
    {
        public long? RightsStamp { get; set; }
        public long? FoldersStamp { get; set; }
        public long? GroupsStamp { get; set; }

        public Version ToVersion() => new(RightsStamp ?? 0, FoldersStamp ?? 0, GroupsStamp ?? 0);
    }

    private sealed class RoleRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? BuiltIn { get; set; }
        public string FolderDefault { get; set; } = "[]";
        public string PrinterDefault { get; set; } = "[]";
    }

    private sealed class PermissionRow
    {
        public string RoleId { get; set; } = "";
        public string Permission { get; set; } = "";
    }

    private sealed class OverrideRow
    {
        public string RoleId { get; set; } = "";
        public string TargetKind { get; set; } = "";
        public string TargetId { get; set; } = "";
        public string Rights { get; set; } = "[]";
    }
}

/// <summary>Rechte als JSON-Liste in Spalten; Werte einer neueren Fassung werden übergangen.</summary>
internal static class RightsText
{
    public static int Folder(string json) => RightsCatalog.Mask(Parse<FolderRight>(json));

    public static int Printer(string json) => RightsCatalog.Mask(Parse<PrinterRight>(json));

    public static string Write(IEnumerable<FolderRight> rights) => SetzereiJson.Write(RightsCatalog.FolderRights(RightsCatalog.Mask(rights)));

    public static string Write(IEnumerable<PrinterRight> rights) => SetzereiJson.Write(RightsCatalog.PrinterRights(RightsCatalog.Mask(rights)));

    private static IEnumerable<T> Parse<T>(string json) where T : struct, Enum
    {
        foreach (var text in SetzereiJson.ReadList(json))
        {
            if (EnumText.TryParse<T>(text, out var right)) yield return right;
        }
    }
}

/// <summary>Arten von Konten in den Rollenmitgliedern.</summary>
public enum PrincipalKind
{
    /// <summary>Benutzer.</summary>
    User,

    /// <summary>Gruppe.</summary>
    Group,

    /// <summary>API-Zugang.</summary>
    ApiClient,
}

/// <summary>Kennzeichen der mitgelieferten Rollen.</summary>
public static class BuiltInRoles
{
    /// <summary>Alle Rechte, unveränderlich.</summary>
    public const string Administrator = "administrator";

    /// <summary>Gestaltet Vorlagen.</summary>
    public const string Designer = "designer";

    /// <summary>Prüft und gibt frei.</summary>
    public const string Approver = "approver";

    /// <summary>Prüft vorab; freigeben muss danach ein Freigeber.</summary>
    public const string Reviewer = "reviewer";

    /// <summary>Druckt.</summary>
    public const string Operator = "operator";

    /// <summary>Sieht zu.</summary>
    public const string Viewer = "viewer";

    /// <summary>Reihenfolge der Darstellung.</summary>
    public static IReadOnlyList<string> All { get; } = [Administrator, Designer, Reviewer, Approver, Operator, Viewer];
}
