// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Umsetzung von <see cref="IPrinterDirectory"/>.</summary>
internal sealed class PrinterDirectory(Db db, PrinterStore store) : IPrinterDirectory
{
    public async Task<PrinterInfo> FindAsync(IAccess access, string idOrName, PrinterRight right, CancellationToken ct = default) => await db.ReadAsync(async r =>
    {
        // Namen sind frei wählbar und könnten wie eine Kennung aussehen: Die Kennung gilt zuerst.
        var row = await PrinterStore.FindAsync(r, idOrName) ?? (await PrinterStore.QueryAsync(r, "p.name_key = @key", new { key = NameKey.Of(idOrName) })).FirstOrDefault() ?? throw CommonErrors.NotFound.Error();
        access.RequirePrinterGroup(row.GroupId, right);
        return (await store.InfosAsync(r, [row]))[0];
    }, ct);

    public async Task<IReadOnlyList<PrinterInfo>> ListAsync(IAccess access, PrinterRight right, CancellationToken ct = default)
    {
        var (condition, groups) = access.PrinterGroups(right).Sql("p.group_id", "groups");
        return await db.ReadAsync(async r => await store.InfosAsync(r, await PrinterStore.QueryAsync(r, $"p.enabled = 1 AND {condition}", new { groups })), ct);
    }

    public async Task<IReadOnlyDictionary<string, PrinterInfo>> GetAsync(DbSession session, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return new Dictionary<string, PrinterInfo>();
        var infos = await store.InfosAsync(session, await PrinterStore.QueryAsync(session, "p.id {IN ids}", new { ids = JsonList.Of(ids) }));
        return infos.ToDictionary(p => p.Id, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<PrinterInfo>> QueuesAsync(DbSession session) => await store.InfosAsync(session, await PrinterStore.QueryAsync(session, "p.connection <> 'group'"));
}
