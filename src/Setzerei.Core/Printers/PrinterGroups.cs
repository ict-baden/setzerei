// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Druckergruppe.</summary>
public sealed record PrinterGroupItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name, eindeutig innerhalb der übergeordneten Gruppe.</summary>
    public required string Name { get; init; }

    /// <summary>Übergeordnete Gruppe; <c>null</c> ganz oben oder wenn der Anfragende sie nicht sieht.</summary>
    public string? ParentId { get; init; }

    /// <summary>Namen vom obersten sichtbaren Knoten bis zu diesem.</summary>
    public required IReadOnlyList<string> Path { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Drucker direkt in dieser Gruppe.</summary>
    public required int PrinterCount { get; init; }

    /// <summary>Computer direkt in dieser Gruppe.</summary>
    public int ComputerCount { get; init; }

    /// <summary>Zustände der sichtbaren Drucker einschließlich der Untergruppen.</summary>
    public required PrinterCounts Counts { get; init; }

    /// <summary>Rechte des Anfragenden an der Gruppe.</summary>
    public required IReadOnlyList<PrinterRight> Rights { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neue oder geänderte Druckergruppe; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record PrinterGroupInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Übergeordnete Gruppe; <c>null</c> = ganz oben.</summary>
    public Optional<string?> ParentId { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }
}

/// <summary>Der Baum der Druckergruppen für die Rechteprüfung.</summary>
internal sealed class PrinterGroupTree : IHierarchySource
{
    public HierarchyKind Kind => HierarchyKind.PrinterGroup;

    public Task<IReadOnlyList<HierarchyNode>> LoadAsync(DbSession session) => NodesAsync(session);

    public static async Task<IReadOnlyList<HierarchyNode>> NodesAsync(DbSession session) =>
        [.. (await session.QueryAsync<Row>("SELECT id, parent_id, name FROM printer_groups ORDER BY name_key, id")).Select(r => new HierarchyNode(r.Id, r.ParentId, r.Name))];

    /// <summary>Die Gruppe und alles darunter.</summary>
    public static IReadOnlyList<string> Below(IReadOnlyList<HierarchyNode> nodes, string id)
    {
        var children = nodes.ToLookup(n => n.ParentId ?? "", n => n.Id, StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var open = new Stack<string>([id]);
        while (open.TryPop(out var next))
        {
            if (!found.Add(next)) continue;
            foreach (var child in children[next]) open.Push(child);
        }
        return [.. found];
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string? ParentId { get; set; }
        public string Name { get; set; } = "";
    }
}

/// <summary>
/// Druckergruppen verwalten. Verlangt <see cref="Permissions.PrintersManageGroups"/> und an den betroffenen Gruppen
/// <see cref="PrinterRight.Manage"/>, denn die Lage im Baum entscheidet über geerbte Rechte.
/// </summary>
internal sealed class PrinterGroupService(Db db, PrinterService printers, IStamps stamps, IRightsMaintenance rights, IAuditLog audit, IEventHub events, Clock clock)
{
    private const int MaxDepth = 10;

    /// <summary>Alle sichtbaren Gruppen, nach Pfad.</summary>
    public async Task<IReadOnlyList<PrinterGroupItem>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        var counts = (await printers.CountRowsAsync(access, ct)).ToLookup(c => c.GroupId ?? "", StringComparer.Ordinal);
        return await db.ReadAsync(async r =>
        {
            var computers = (await r.QueryAsync<ComputerCountRow>("SELECT group_id, COUNT(*) AS count FROM computers WHERE group_id IS NOT NULL GROUP BY group_id")).ToDictionary(c => c.GroupId, c => c.Count, StringComparer.Ordinal);
            return (IReadOnlyList<PrinterGroupItem>)[.. Items(access, await r.QueryAsync<Row>("SELECT * FROM printer_groups ORDER BY name_key, id"), counts).Select(g => g with { ComputerCount = computers.GetValueOrDefault(g.Id) })];
        }, ct);
    }

    public async Task<PrinterGroupItem> GetAsync(IAccess access, string id, CancellationToken ct = default) =>
        (await ListAsync(access, ct)).FirstOrDefault(g => g.Id == id) ?? throw CommonErrors.NotFound.Error();

    public async Task<PrinterGroupItem> CreateAsync(IAccess access, PrinterGroupInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManageGroups);
        return await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, HierarchyStamps.PrinterGroups);
            var group = Apply(new Row { Id = Ids.New(), CreatedAt = clock.Now, UpdatedAt = clock.Now, Version = 1 }, input);
            var nodes = await PrinterGroupTree.NodesAsync(tx);
            RequireParent(access, nodes, group.Id, group.ParentId);
            await tx.ExecuteAsync(
                """
                INSERT INTO printer_groups (id, parent_id, name, name_key, description, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @ParentId, @Name, @nameKey, @Description, @now, @by, @now, @by, 1)
                """, new { group.Id, group.ParentId, group.Name, nameKey = NameKey.Of(group.Name), group.Description, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "printerGroup.created", group, new AuditChanges().Add("name", null, group.Name).Add("parentGroup", null, NameOf(nodes, group.ParentId)).Add("description", null, group.Description), "created");
            // Die eigenen Rechte kennen die neue Gruppe erst bei der nächsten Anfrage; bis dahin gelten die geerbten.
            return Item(group, [.. PathOf(nodes, access, group.ParentId), group.Name], [], access, group.ParentId);
        }, ct);
    }

    public async Task<PrinterGroupItem> UpdateAsync(IAccess access, string id, PrinterGroupInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManageGroups);
        await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, HierarchyStamps.PrinterGroups);
            var old = await LoadAsync(tx, access, id, version);
            var group = Apply(old, input);
            var nodes = await PrinterGroupTree.NodesAsync(tx);
            if (group.ParentId != old.ParentId)
            {
                RequireParent(access, nodes, id, group.ParentId);
                if (!access.HasPrinterGroup(old.ParentId, PrinterRight.Manage)) throw CommonErrors.Forbidden.With(("permission", "printer.manage"));
            }
            var changes = new AuditChanges().Add("name", old.Name, group.Name).Add("description", old.Description, group.Description);
            if (group.ParentId != old.ParentId) changes.Add("parentGroup", NameOf(nodes, old.ParentId), NameOf(nodes, group.ParentId));
            if (!changes.Any) return;
            await tx.ExecuteOneAsync(
                "UPDATE printer_groups SET parent_id = @ParentId, name = @Name, name_key = @nameKey, description = @Description, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @version",
                new { group.Id, group.ParentId, group.Name, nameKey = NameKey.Of(group.Name), group.Description, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), version });
            await RecordAsync(tx, access, "printerGroup.updated", group, changes, "updated");
        }, ct);
        return await ReloadAsync(access, id, ct);
    }

    /// <summary>
    /// Löscht eine Gruppe. Enthält sie noch etwas, geht das nur mit <paramref name="moveContents"/>: Drucker, Computer und Untergruppen kommen dann in
    /// die übergeordnete Gruppe.
    /// </summary>
    public async Task DeleteAsync(IAccess access, string id, int version, bool moveContents, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManageGroups);
        await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, HierarchyStamps.PrinterGroups);
            var group = await LoadAsync(tx, access, id, version);
            var inside = await tx.QueryAsync<string>("SELECT id FROM printers WHERE group_id = @id", new { id });
            var children = await tx.QueryAsync<Row>("SELECT * FROM printer_groups WHERE parent_id = @id ORDER BY name_key", new { id });
            var computers = await tx.QueryAsync<string>("SELECT id FROM computers WHERE group_id = @id", new { id });
            if (inside.Count + children.Count + computers.Count > 0)
            {
                if (!moveContents) throw PrinterErrors.GroupNotEmpty.With(("printers", inside.Count), ("groups", children.Count), ("computers", computers.Count));
                if (!access.HasPrinterGroup(group.ParentId, PrinterRight.Manage)) throw CommonErrors.Forbidden.With(("permission", "printer.manage"));
                var by = access.Actor.ToRef().ToColumn();
                var args = new { id, parent = group.ParentId, now = clock.UnixMs, by };
                await tx.ExecuteAsync("UPDATE printers SET group_id = @parent, updated_at = @now, updated_by = @by, version = version + 1 WHERE group_id = @id", args);
                await tx.ExecuteAsync("UPDATE printer_groups SET parent_id = @parent, updated_at = @now, updated_by = @by, version = version + 1 WHERE parent_id = @id", args);
                await tx.ExecuteAsync("UPDATE computers SET group_id = @parent, updated_at = @now, updated_by = @by, version = version + 1 WHERE group_id = @id", args);
                foreach (var computer in computers) events.PublishAfter(tx, Computers.ComputersModule.Topic, new { type = "computer", id = computer, change = "updated" }, PrinterStatusService.Scope(group.ParentId));
                foreach (var printer in inside) events.PublishAfter(tx, PrintersModule.Topic, new { type = "printer", id = printer, change = "updated" }, PrinterStatusService.Scope(group.ParentId));
            }
            await tx.ExecuteOneAsync("DELETE FROM printer_groups WHERE id = @id", new { id });
            await rights.TargetsDeletedAsync(tx, HierarchyKind.PrinterGroup, [id]);
            var nodes = await PrinterGroupTree.NodesAsync(tx);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("printers", "printerGroup.deleted")
            {
                Target = new AuditTarget("printerGroup", id, group.Name),
                Changes = inside.Count + children.Count + computers.Count == 0 ? [] : new AuditChanges().Add("contentsMovedTo", null, NameOf(nodes, group.ParentId) ?? "/").Items,
            });
            events.PublishAfter(tx, PrintersModule.Topic, new { type = "group", id, change = "deleted" }, PrinterStatusService.Scope(group.ParentId));
        }, ct);
    }

    /// <summary>Findet eine Gruppe nach ihrem Pfad mit <c>/</c> (Import); auch ein einzelner Name reicht, wenn er eindeutig ist.</summary>
    internal static string? Resolve(IReadOnlyList<HierarchyNode> nodes, string path)
    {
        var parts = path.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(NameKey.Of).ToList();
        if (parts.Count == 0) return null;
        string? parent = null;
        foreach (var part in parts)
        {
            var node = nodes.FirstOrDefault(n => n.ParentId == parent && NameKey.Of(n.Name) == part);
            if (node is null) return parts.Count == 1 && nodes.Where(n => NameKey.Of(n.Name) == part).ToList() is [var only] ? only.Id : null;
            parent = node.Id;
        }
        return parent;
    }

    /// <summary>Pfad einer Gruppe für den Export.</summary>
    internal static string PathText(IReadOnlyList<HierarchyNode> nodes, string? id)
    {
        var tree = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var names = new List<string>();
        for (var node = id is null ? null : tree.GetValueOrDefault(id); node is not null && names.Count <= nodes.Count; node = node.ParentId is null ? null : tree.GetValueOrDefault(node.ParentId)) names.Insert(0, node.Name);
        return string.Join("/", names);
    }

    private async Task<PrinterGroupItem> ReloadAsync(IAccess access, string id, CancellationToken ct)
    {
        var counts = (await printers.CountRowsAsync(access, ct)).ToLookup(c => c.GroupId ?? "", StringComparer.Ordinal);
        return await db.ReadAsync(async r =>
        {
            var rows = await r.QueryAsync<Row>("SELECT * FROM printer_groups ORDER BY name_key, id");
            // Nach dem Verschieben können die Rechte dieser Anfrage noch dem alten Platz entsprechen; geändert hat der Anfragende sie eben erst.
            return Items(access, rows, counts).FirstOrDefault(g => g.Id == id)
                ?? (rows.FirstOrDefault(g => g.Id == id) is { } row ? Item(row, [row.Name], [], access, row.Id) : throw CommonErrors.NotFound.Error());
        }, ct);
    }

    private static List<PrinterGroupItem> Items(IAccess access, IReadOnlyList<Row> rows, ILookup<string, CountRow> counts)
    {
        var nodes = rows.Select(r => new HierarchyNode(r.Id, r.ParentId, r.Name)).ToList();
        return
        [
            .. rows.Where(g => access.HasPrinterGroup(g.Id, PrinterRight.See))
                .Select(g => Item(g, PathOf(nodes, access, g.Id), [.. PrinterGroupTree.Below(nodes, g.Id).SelectMany(id => counts[id])], access, g.Id) with { PrinterCount = counts[g.Id].Count() })
                .OrderBy(g => string.Join('\u0001', g.Path.Select(NameKey.Of)), StringComparer.Ordinal),
        ];
    }

    private static PrinterGroupItem Item(Row g, IReadOnlyList<string> path, IReadOnlyCollection<CountRow> below, IAccess access, string? rightsAt) => new()
    {
        Id = g.Id, Name = g.Name, ParentId = g.ParentId is not null && access.HasPrinterGroup(g.ParentId, PrinterRight.See) ? g.ParentId : null, Path = path, Description = g.Description,
        PrinterCount = 0, Counts = PrinterService.Count(below), Rights = [.. Enum.GetValues<PrinterRight>().Where(right => access.HasPrinterGroup(rightsAt, right))], CreatedAt = g.CreatedAt, UpdatedAt = g.UpdatedAt,
        Version = g.Version,
    };

    /// <summary>Pfad ab dem obersten Vorfahren, den der Anfragende ohne Lücke sieht.</summary>
    private static List<string> PathOf(IReadOnlyList<HierarchyNode> nodes, IAccess access, string? id)
    {
        var tree = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var names = new List<string>();
        while (id is not null && names.Count <= nodes.Count && tree.TryGetValue(id, out var node) && access.HasPrinterGroup(id, PrinterRight.See))
        {
            names.Insert(0, node.Name);
            id = node.ParentId;
        }
        return names;
    }

    private static string? NameOf(IReadOnlyList<HierarchyNode> nodes, string? id) => id is null ? null : nodes.FirstOrDefault(n => n.Id == id)?.Name;

    private static async Task<Row> LoadAsync(DbTx tx, IAccess access, string id, int version)
    {
        var group = await tx.FirstAsync<Row>("SELECT * FROM printer_groups WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        access.RequirePrinterGroup(id, PrinterRight.Manage);
        return group.Version == version ? group : throw CommonErrors.Changed.With(("version", group.Version));
    }

    private static Row Apply(Row old, PrinterGroupInput input)
    {
        var validation = new Validation();
        var group = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
            ParentId = input.ParentId.HasValue ? string.IsNullOrEmpty(input.ParentId.Value) ? null : input.ParentId.Value : old.ParentId,
        };
        if (group.Name.Contains('/')) validation.Add("name", "printers.groupNameSlash"); // trennt im Import die Ebenen
        validation.ThrowIfInvalid();
        return group;
    }

    /// <summary>Die neue Obergruppe gibt es, sie liegt nicht unter der Gruppe selbst, und der Anfragende verwaltet sie.</summary>
    private static void RequireParent(IAccess access, IReadOnlyList<HierarchyNode> nodes, string id, string? parentId)
    {
        var validation = new Validation();
        if (parentId is not null && (nodes.All(n => n.Id != parentId) || !access.HasPrinterGroup(parentId, PrinterRight.See))) validation.Add("parentId", "common.unknownReference").ThrowIfInvalid();
        if (!access.HasPrinterGroup(parentId, PrinterRight.Manage)) validation.Add("parentId", parentId is null ? "printers.parentRequired" : "printers.groupForbidden");
        var below = PrinterGroupTree.Below(nodes, id);
        if (parentId is not null && below.Contains(parentId)) validation.Add("parentId", "printers.groupCycle");
        else if (DepthOf(parentId) + below.Max(b => DepthOf(b) - DepthOf(id)) + 1 > MaxDepth) validation.Add("parentId", "printers.groupTooDeep", ("max", MaxDepth));
        validation.ThrowIfInvalid();

        int DepthOf(string? node)
        {
            var depth = 0;
            for (var current = nodes.FirstOrDefault(n => n.Id == node); current is not null && depth <= nodes.Count; current = nodes.FirstOrDefault(n => n.Id == current.ParentId)) depth++;
            return depth;
        }
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row group, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("printers", action) { Target = new AuditTarget("printerGroup", group.Id, group.Name), Changes = changes.Items });
        events.PublishAfter(tx, PrintersModule.Topic, new { type = "group", id = group.Id, change }, PrinterStatusService.Scope(group.Id));
    }

    private sealed class ComputerCountRow
    {
        public string GroupId { get; set; } = "";
        public int Count { get; set; }
    }

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string? ParentId { get; set; }
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public int Version { get; set; }
    }
}
