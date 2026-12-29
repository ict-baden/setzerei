// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Setzerei.Core.Data;

namespace Setzerei.Core.Printing;

/// <summary>
/// Fasst kleine Schreibvorgänge verschiedener Aufträge zu einer Transaktion zusammen. SQLite hat einen Schreiber und wartet bei jedem
/// Commit auf die Platte; gemeinsam geschrieben, hängt der Durchsatz nicht mehr an der Zahl der Commits. Scheitert ein Bündel, läuft jeder
/// Vorgang einzeln, sodass ein Fehler nur seinen eigenen trifft. PostgreSQL schreibt nebenläufig und bekommt jeden Vorgang für sich.
/// </summary>
internal sealed class WriteBatcher(Db db)
{
    /// <summary>Vorgänge je Transaktion.</summary>
    private const int MaxItems = 64;

    private readonly ConcurrentQueue<Item> _queue = new();
    private int _running;

    /// <summary>
    /// Führt <paramref name="write"/> in einer Schreibtransaktion aus. Wie bei <see cref="Db.WriteAsync{T}"/> kann es mehrmals laufen und
    /// darf nur die Datenbank und eigene lokale Werte ändern.
    /// </summary>
    public async Task<T> WriteAsync<T>(Func<DbTx, Task<T>> write, CancellationToken ct = default)
    {
        if (db.Kind != DatabaseKind.Sqlite) return await db.WriteAsync(write, ct);
        ct.ThrowIfCancellationRequested();
        T result = default!;
        var item = new Item(async tx => result = await write(tx), ct);
        _queue.Enqueue(item);
        if (Interlocked.CompareExchange(ref _running, 1, 0) == 0) _ = Task.Run(DrainAsync, CancellationToken.None);
        await item.Done.Task;
        return result;
    }

    /// <summary>Wie <see cref="WriteAsync{T}"/>, ohne Ergebnis.</summary>
    public Task WriteAsync(Func<DbTx, Task> write, CancellationToken ct = default) => WriteAsync(async tx =>
    {
        await write(tx);
        return true;
    }, ct);

    private async Task DrainAsync()
    {
        do
        {
            while (Take() is { Count: > 0 } items) await RunAsync(items);
            Volatile.Write(ref _running, 0);
            // Kam zwischen dem letzten Blick und dem Zurücksetzen etwas dazu, hat niemand sonst angefangen.
        }
        while (!_queue.IsEmpty && Interlocked.CompareExchange(ref _running, 1, 0) == 0);
    }

    private List<Item> Take()
    {
        var items = new List<Item>();
        while (items.Count < MaxItems && _queue.TryDequeue(out var item))
        {
            if (item.Ct.IsCancellationRequested) item.Done.TrySetCanceled(item.Ct);
            else items.Add(item);
        }
        return items;
    }

    private async Task RunAsync(List<Item> items)
    {
        if (items.Count > 1)
        {
            try
            {
                await db.WriteAsync(async tx =>
                {
                    foreach (var item in items) await item.Write(tx);
                });
                foreach (var item in items) item.Done.TrySetResult();
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // einzeln, damit jeder seinen eigenen Ausgang bekommt
            }
        }
        foreach (var item in items)
        {
            try
            {
                await db.WriteAsync(item.Write);
                item.Done.TrySetResult();
            }
            catch (Exception ex)
            {
                item.Done.TrySetException(ex);
            }
        }
    }

    private sealed record Item(Func<DbTx, Task> Write, CancellationToken Ct)
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
