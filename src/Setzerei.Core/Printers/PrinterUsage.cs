// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Wo Drucker verwendet werden. Verbünde und Umleitungen fehlen: Sie verhindern das Löschen ohnehin.</summary>
internal sealed class PrinterUsage(Db db, UsageService usage)
{
    /// <summary>Web-Anwendungen, Arbeitsplätze und Automatiken, die einen der Drucker verwenden. Was der Handelnde nicht sehen darf, gilt als nicht vorhanden.</summary>
    public async Task<UsageInfo> OfAsync(IAccess access, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var subjects = await db.ReadAsync(async r =>
        {
            var groups = (await PrinterGroupTree.NodesAsync(r)).ToDictionary(n => n.Id, StringComparer.Ordinal);
            var printers = await r.QueryAsync<Row>("SELECT id, name, group_id FROM printers WHERE id {IN ids}", new { ids = JsonList.Of(ids) });
            return printers.Where(p => access.HasPrinterGroup(p.GroupId, PrinterRight.See)).Select(p => new UsageSubject(UsageKind.Printer, p.Id, p.Name) { Within = Up(groups, p.GroupId) }).ToList();
        }, ct);
        if (subjects.Count == 0) throw CommonErrors.NotFound.Error();
        return await usage.OfAsync(access, subjects, null, [], ct);
    }

    private static List<string> Up(Dictionary<string, HierarchyNode> groups, string? id)
    {
        var path = new List<string>();
        while (id is not null && groups.TryGetValue(id, out var node) && !path.Contains(id)) (path, id) = ([.. path, id], node.ParentId);
        return path;
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? GroupId { get; set; }
    }
}
