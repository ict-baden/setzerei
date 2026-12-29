// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Was der Abgleich hier verwendet: Quellen den Zielordner und die Drucker, Verbindungen und Ersetzungstabellen ihrer Zuordnung, Zugänge die
/// Ordner, die sie anderen Servern zeigen. Ein Zugang zur ganzen Ablage nennt nichts Bestimmtes und fehlt deshalb.
/// </summary>
internal sealed class ExchangeUsage(Db db) : IUsageSource
{
    private const string Source = "syncSource";
    private const string Partner = "syncPartner";

    /// <inheritdoc/>
    public async Task<IReadOnlyList<UsagePlace>> OfAsync(IReadOnlyList<UsageSubject> subjects, CancellationToken ct = default)
    {
        var library = subjects.Where(s => s.Kind is UsageKind.File or UsageKind.Folder).ToList();
        var mapped = subjects.Select(s => (Kind: KindOf(s.Kind), s.Id)).Where(s => s.Kind is not null).GroupBy(s => s.Kind!, s => s.Id, StringComparer.Ordinal).ToList();
        return await db.ReadAsync(async r =>
        {
            var places = new List<UsagePlace>();
            foreach (var group in mapped)
            {
                var rows = await r.QueryAsync<Row>(
                    "SELECT DISTINCT s.id, s.name FROM exchange_maps m JOIN exchange_sources s ON s.id = m.source_id WHERE m.kind = @kind AND m.local_id {IN ids}", new { kind = group.Key, ids = JsonList.Of(group) });
                places.AddRange(rows.Select(s => Place(Source, s, UsageVia.Direct)));
            }
            if (library.Count == 0) return places;
            var folders = library.Where(s => s.Kind == UsageKind.Folder).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            if (folders.Count > 0)
            {
                foreach (var source in await r.QueryAsync<Row>("SELECT id, name, definition AS detail FROM exchange_sources"))
                {
                    if (SetzereiJson.Read<SyncDefinition>(source.Detail)?.TargetFolderId is { } target && folders.Contains(target)) places.Add(Place(Source, source, UsageVia.Direct));
                }
            }
            foreach (var partner in await r.QueryAsync<Row>("SELECT id, name, folders AS detail FROM exchange_partners WHERE folders IS NOT NULL"))
            {
                var shown = SetzereiJson.ReadList(partner.Detail);
                if (shown.Any(folders.Contains)) places.Add(Place(Partner, partner, UsageVia.Direct));
                else if (library.Any(s => s.Within.Any(shown.Contains))) places.Add(Place(Partner, partner, UsageVia.Group));
            }
            return places;
        }, ct);
    }

    private static string? KindOf(UsageKind kind) => kind switch
    {
        UsageKind.Printer => EnumText.Of(ExchangeReferenceKind.Printer), UsageKind.Connection => EnumText.Of(ExchangeReferenceKind.Connection), UsageKind.Replacement => EnumText.Of(ExchangeReferenceKind.Replacement), _ => null,
    };

    private static UsagePlace Place(string kind, Row row, UsageVia via) => new(kind, row.Id, row.Name, via) { Permission = Permissions.OperationsSync };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Detail { get; set; }
    }
}
