// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Exchange;

/// <summary>Was an der Quelle „Drucker Halle 3“ ist, heißt hier vielleicht anders: Zuordnungen je Quelle, mit Vorschlag nach dem Namen.</summary>
internal static class SyncMaps
{
    /// <summary>Tabelle je Art; Dateien und Ordner ordnet der Abgleich selbst zu.</summary>
    private static readonly Dictionary<ExchangeReferenceKind, string> Tables = new()
    {
        [ExchangeReferenceKind.Printer] = "printers", [ExchangeReferenceKind.PrinterGroup] = "printer_groups", [ExchangeReferenceKind.Connection] = "variables_connections", [ExchangeReferenceKind.Replacement] = "variables_replacements",
        [ExchangeReferenceKind.Webhook] = "webhooks",
    };

    /// <summary>Namen hier zu Kennungen; was es nicht gibt, fehlt.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> NamesAsync(DbSession session, ExchangeReferenceKind kind, IReadOnlyCollection<string> ids) =>
        ids.Count == 0 || !Tables.TryGetValue(kind, out var table) ? new Dictionary<string, string>()
            : (await session.QueryAsync<NamedRef>($"SELECT id, name FROM {table} WHERE id {{IN ids}}", new { ids = JsonList.Of(ids) })).ToDictionary(n => n.Id, n => n.Name);

    /// <summary>Trägt neue Verweise ein und schlägt Gleichnamiges vor. Was jemand zugeordnet hat, bleibt.</summary>
    public static async Task LearnAsync(DbTx tx, string sourceId, IReadOnlyCollection<FeedUse> uses)
    {
        foreach (var group in uses.Where(u => Tables.ContainsKey(u.Kind)).DistinctBy(u => (u.Kind, u.Id)).GroupBy(u => u.Kind))
        {
            var kind = EnumText.Of(group.Key);
            var table = Tables[group.Key];
            var known = (await tx.QueryAsync<MapRow>("SELECT * FROM exchange_maps WHERE source_id = @sourceId AND kind = @kind", new { sourceId, kind })).ToDictionary(m => m.RemoteId);
            var alive = (await NamesAsync(tx, group.Key, [.. known.Values.Select(m => m.LocalId).OfType<string>()])).Keys.ToHashSet(StringComparer.Ordinal);
            // name_key fehlt manchen Tabellen; NameKey im Speicher vergleicht überall gleich.
            var here = (await tx.QueryAsync<NamedRef>($"SELECT id, name FROM {table}")).GroupBy(n => NameKey.Of(n.Name)).ToDictionary(g => g.Key, g => g.First().Id);
            foreach (var use in group)
            {
                var old = known.GetValueOrDefault(use.Id);
                var local = old?.LocalId is { } chosen && alive.Contains(chosen) ? chosen : here.GetValueOrDefault(NameKey.Of(use.Name));
                await tx.ExecuteAsync(
                    """
                    INSERT INTO exchange_maps (source_id, kind, remote_id, remote_name, local_id) VALUES (@sourceId, @kind, @Id, @Name, @local)
                    ON CONFLICT (source_id, kind, remote_id) DO UPDATE SET remote_name = excluded.remote_name, local_id = excluded.local_id
                    """, new { sourceId, kind, use.Id, use.Name, local });
            }
        }
    }

    /// <summary>Kennungen hier zu allen Verweisen, die sich auflösen lassen: Zuordnungen und Abgeglichenes.</summary>
    public static async Task<IReadOnlyDictionary<(ExchangeReferenceKind, string), string>> ResolveAsync(DbSession session, string sourceId)
    {
        var result = new Dictionary<(ExchangeReferenceKind, string), string>();
        foreach (var known in await session.QueryAsync<KnownRow>(
            """
            SELECT i.* FROM exchange_items i WHERE i.source_id = @sourceId AND i.local_id IS NOT NULL AND ((i.kind = 'file' AND i.local_id IN (SELECT id FROM library_files WHERE trash_id IS NULL))
                OR (i.kind = 'folder' AND i.local_id IN (SELECT id FROM library_folders WHERE trash_id IS NULL)) OR (i.kind = 'connection' AND i.local_id IN (SELECT id FROM variables_connections)))
            """, new { sourceId }))
            result[(EnumText.Parse<ExchangeReferenceKind>(known.Kind), known.RemoteId)] = known.LocalId!;
        foreach (var group in (await session.QueryAsync<MapRow>("SELECT * FROM exchange_maps WHERE source_id = @sourceId AND local_id IS NOT NULL", new { sourceId })).GroupBy(m => m.Kind))
        {
            var kind = EnumText.Parse<ExchangeReferenceKind>(group.Key);
            var alive = await NamesAsync(session, kind, [.. group.Select(m => m.LocalId!)]);
            foreach (var map in group.Where(m => alive.ContainsKey(m.LocalId!))) result[(kind, map.RemoteId)] = map.LocalId!;
        }
        return result;
    }
}
