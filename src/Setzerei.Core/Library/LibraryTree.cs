// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Ein Ordner im Baum.</summary>
internal sealed class FolderNode
{
    public string Id { get; set; } = "";
    public string? ParentId { get; set; }
    public string Name { get; set; } = "";
    public string NameKey { get; set; } = "";
    public string? Description { get; set; }
    public string? TrashId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }
}

/// <summary>Alle Ordner eines Standes der Datenbank mit Pfaden; unveränderlich. Ordner im Papierkorb sind nicht dabei.</summary>
internal sealed class LibraryTree
{
    /// <summary>So tief dürfen Ordner geschachtelt sein.</summary>
    public const int MaxDepth = 40;

    private readonly Dictionary<string, FolderNode> _nodes;
    private readonly ILookup<string, FolderNode> _children;
    private readonly ConcurrentDictionary<string, string> _paths = new(StringComparer.Ordinal);

    public LibraryTree(IEnumerable<FolderNode> nodes)
    {
        _nodes = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        _children = _nodes.Values.OrderBy(n => n.NameKey, StringComparer.Ordinal).ToLookup(n => n.ParentId ?? "", StringComparer.Ordinal);
    }

    public IReadOnlyCollection<FolderNode> Nodes => _nodes.Values;

    public FolderNode? Find(string? id) => id is null ? null : _nodes.GetValueOrDefault(id);

    public IEnumerable<FolderNode> Children(string? parentId) => _children[parentId ?? ""];

    /// <summary>Pfad ohne führenden Schrägstrich; leer für die Wurzel.</summary>
    public string PathOf(string? id) => id is null ? "" : _paths.GetOrAdd(id, i => string.Join('/', Up(i).Reverse().Select(n => n.Name)));

    /// <summary>Pfad einer Datei.</summary>
    public string PathOf(string? folderId, string name) => folderId is null ? name : $"{PathOf(folderId)}/{name}";

    /// <summary>Der Ordner und seine Vorfahren, von unten nach oben.</summary>
    public IEnumerable<FolderNode> Up(string? id)
    {
        var node = Find(id);
        for (var steps = 0; node is not null && steps <= _nodes.Count; steps++)
        {
            yield return node;
            node = Find(node.ParentId);
        }
    }

    /// <summary>Der Ordner und alles darunter, Eltern vor Kindern.</summary>
    public IEnumerable<FolderNode> Down(string id)
    {
        if (Find(id) is not { } start) yield break;
        var open = new Queue<FolderNode>([start]);
        while (open.TryDequeue(out var node))
        {
            yield return node;
            foreach (var child in Children(node.Id)) open.Enqueue(child);
        }
    }

    /// <summary>Stufen unter <paramref name="id"/>, der Ordner selbst zählt als eine.</summary>
    public int Height(string id) => 1 + Children(id).Select(c => Height(c.Id)).DefaultIfEmpty(0).Max();

    public bool IsInside(string? id, string ancestorId) => Up(id).Any(n => n.Id == ancestorId);

    /// <summary>Kind mit diesem Namen, ohne Rücksicht auf Groß-/Kleinschreibung.</summary>
    public FolderNode? Child(string? parentId, string name)
    {
        var key = NameKey.Of(name);
        return Children(parentId).FirstOrDefault(c => c.NameKey == key);
    }

    /// <summary>Derselbe Baum, als wären die fehlenden Ordner eines Weges schon angelegt, und der letzte davon. Ihre Kennungen gibt es sonst nirgends.</summary>
    public (LibraryTree Tree, string? FolderId) With(string? parentId, IReadOnlyList<string> way)
    {
        var target = parentId;
        var added = new List<FolderNode>();
        foreach (var name in way)
        {
            var next = added.Count > 0 ? null : Child(target, name);
            if (next is null) added.Add(next = new FolderNode { Id = $"neu:{added.Count}", ParentId = target, Name = name, NameKey = NameKey.Of(name) });
            target = next.Id;
        }
        return (added.Count == 0 ? this : new LibraryTree(_nodes.Values.Concat(added)), target);
    }

    /// <summary>Ordner zu Pfadteilen; <c>false</c>, wenn einer fehlt.</summary>
    public bool TryResolve(IEnumerable<string> parts, out string? folderId)
    {
        folderId = null;
        foreach (var part in parts)
        {
            if (Child(folderId, part) is not { } next) return false;
            folderId = next.Id;
        }
        return true;
    }
}

/// <summary>Lädt den Ordnerbaum; außerhalb von Änderungen aus dem Zwischenspeicher, solange sich kein Ordner geändert hat.</summary>
internal sealed class LibraryTrees(IStamps stamps) : IHierarchySource
{
    private volatile Entry? _current;

    /// <inheritdoc/>
    public HierarchyKind Kind => HierarchyKind.Folder;

    /// <summary>Auch gelöschte Ordner behalten ihre Rechte: Wer den Papierkorb sieht, darf darin nicht mehr sehen als vorher.</summary>
    public Task<IReadOnlyList<HierarchyNode>> LoadAsync(DbSession session) => LoadNodesAsync(session);

    /// <summary>Baum zum aktuellen Stand, nur in Lesesitzungen.</summary>
    public async Task<LibraryTree> GetAsync(DbSession session)
    {
        if (session is DbTx) return await FreshAsync(session);
        var stamp = await stamps.GetAsync(session, HierarchyStamps.Folders);
        if (_current is { } current && current.Stamp == stamp) return current.Tree;
        // Der Stand wird vor den Ordnern gelesen: Kommt eine Änderung dazwischen, passt er nicht mehr und der nächste Aufruf lädt neu.
        var tree = await FreshAsync(session);
        _current = new Entry(stamp, tree);
        return tree;
    }

    /// <summary>Baum, wie ihn die laufende Transaktion sieht.</summary>
    public async Task<LibraryTree> FreshAsync(DbSession session) => new(await session.QueryAsync<FolderNode>("SELECT * FROM library_folders WHERE trash_id IS NULL"));

    /// <summary>Beginnt eine Änderung am Baum: Alle solchen Änderungen laufen nacheinander.</summary>
    public async Task<LibraryTree> BeginAsync(DbTx tx)
    {
        await stamps.BumpAsync(tx, HierarchyStamps.Folders);
        return await FreshAsync(tx);
    }

    private static async Task<IReadOnlyList<HierarchyNode>> LoadNodesAsync(DbSession session) =>
        [.. (await session.QueryAsync<FolderNode>("SELECT id, parent_id, name FROM library_folders")).Select(n => new HierarchyNode(n.Id, n.ParentId, n.Name))];

    private sealed record Entry(long Stamp, LibraryTree Tree);
}
