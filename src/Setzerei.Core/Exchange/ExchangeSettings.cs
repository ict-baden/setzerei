// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Exchange;

/// <summary>Übernahme von Beständen (Einstellung <c>exchange.imports</c>).</summary>
public sealed record ImportSettings
{
    /// <summary>Ordner auf dem Server, aus denen übernommen werden darf; vollständige Pfade, auch Freigaben.</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];

    /// <summary>Größte Menge an Dateien einer Übernahme zusammen.</summary>
    public int MaxMegabytes { get; init; } = 2048;

    /// <summary>Höchste Zahl der Dateien einer Übernahme.</summary>
    public int MaxFiles { get; init; } = 10_000;

    /// <summary>Berichte abgeschlossener Übernahmen und Läufe des Abgleichs aufheben.</summary>
    public int KeepDays { get; init; } = 365;
}

/// <summary>Themen für Live-Meldungen.</summary>
internal static class ExchangeTopics
{
    /// <summary>Partner, Quellen und Läufe des Abgleichs.</summary>
    public const string Sync = "sync";

    /// <summary>Übernahmen von Beständen.</summary>
    public const string Imports = "imports";
}

/// <summary>
/// Kennung dieses Servers im Abgleich. Sie steht nur in der Datenbank: Alle Knoten kennen dieselbe, und eine erneuerte gilt überall sofort.
/// </summary>
internal sealed class ExchangeInstance(Data.Db db, Clock clock)
{
    /// <summary>Kennung; entsteht beim ersten Gebrauch.</summary>
    public async Task<string> IdAsync(CancellationToken ct = default) => await db.ReadAsync(ReadAsync, ct) ?? await db.WriteAsync(async tx =>
    {
        // Die Tabelle fasst eine Zeile. Legen zwei Knoten zugleich eine an, gilt für beide die erste.
        await tx.ExecuteAsync("INSERT INTO exchange_instance (id, created_at) VALUES (@id, @now) ON CONFLICT (slot) DO NOTHING", new { id = Ids.New(), now = clock.UnixMs });
        return (await ReadAsync(tx))!;
    }, ct);

    /// <summary>Gibt einem aus einer Sicherung kopierten Server eine eigene Kennung.</summary>
    public async Task<string> RenewAsync(Data.DbTx tx)
    {
        var id = Ids.New();
        await tx.ExecuteAsync("INSERT INTO exchange_instance (id, created_at) VALUES (@id, @now) ON CONFLICT (slot) DO UPDATE SET id = excluded.id, created_at = excluded.created_at", new { id, now = clock.UnixMs });
        return id;
    }

    private static Task<string?> ReadAsync(Data.DbSession session) => session.FirstAsync<string>("SELECT id FROM exchange_instance");
}
