// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Nach einer Wiederherstellung passen offene Läufe nicht mehr zum Stand hier: Sie enden, und der nächste vergleicht neu. Quellen bleiben
/// eingeschaltet, denn geholt wird nur Freigegebenes.
/// </summary>
internal sealed class ExchangeRestoreCleanup(Clock clock) : IRestoreCleanup
{
    /// <inheritdoc/>
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        var now = clock.UnixMs;
        await tx.ExecuteAsync("UPDATE exchange_runs SET state = 'outdated', is_open = 0, finished_at = @now WHERE is_open = 1", new { now });
        await tx.ExecuteAsync("UPDATE exchange_imports SET state = 'canceled', is_open = 0, finished_at = @now, version = version + 1 WHERE is_open = 1", new { now });
    }
}

/// <summary>Räumt alte Läufe, vergessene Übernahmen und die Herkunft gelöschter Fassungen weg.</summary>
internal sealed class ExchangeCleanupTask(Db db, ISettings settings, Clock clock) : IScheduledTask
{
    private const int Batch = 200;

    /// <summary>So lange darf eine angefangene Übernahme liegen; ihre Dateien belegen Platz.</summary>
    private const int ForgottenDays = 7;

    /// <inheritdoc/>
    public string Name => "exchange.cleanup";

    /// <inheritdoc/>
    public TimeSpan Interval => TimeSpan.FromHours(6);

    /// <inheritdoc/>
    public async Task RunAsync(CancellationToken ct)
    {
        var before = clock.Now.AddDays(-(await settings.GetAsync<ImportSettings>(ct)).KeepDays);
        // Der jüngste Lauf jeder Quelle bleibt: An ihm hängt, ob sich etwas fortsetzen lässt.
        await RepeatAsync(
            """
            DELETE FROM exchange_runs WHERE id IN (SELECT r.id FROM exchange_runs r WHERE r.is_open = 0 AND r.created_at < @before
                AND EXISTS (SELECT 1 FROM exchange_runs n WHERE n.source_id = r.source_id AND n.id > r.id) LIMIT @Batch)
            """, before, ct);
        await RepeatAsync("DELETE FROM exchange_imports WHERE id IN (SELECT id FROM exchange_imports WHERE is_open = 0 AND created_at < @before LIMIT @Batch)", before, ct);
        await RepeatAsync("DELETE FROM exchange_imports WHERE id IN (SELECT id FROM exchange_imports WHERE state IN ('collecting', 'ready') AND touched_at < @before LIMIT @Batch)", clock.Now.AddDays(-ForgottenDays), ct);
        await RepeatAsync("DELETE FROM exchange_origins WHERE revision_id IN (SELECT o.revision_id FROM exchange_origins o LEFT JOIN library_revisions r ON r.id = o.revision_id WHERE r.id IS NULL AND o.fetched_at < @before LIMIT @Batch)",
            clock.Now, ct);
    }

    private async Task RepeatAsync(string sql, DateTimeOffset before, CancellationToken ct)
    {
        while (await db.WriteAsync(tx => tx.ExecuteAsync(sql, new { before, Batch }), ct) >= Batch)
        {
        }
    }
}
