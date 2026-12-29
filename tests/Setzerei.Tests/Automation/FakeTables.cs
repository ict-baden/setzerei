// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Setzerei.Core;
using Setzerei.Core.Variables;

namespace Setzerei.Tests.Automation;

/// <summary>
/// Tabellen im Speicher hinter einer echten, eingetragenen Verbindung. Damit laufen die Tests der Automatik ohne fremde Datenbank; Lesen und
/// Schreiben auf einem echten Server prüft <see cref="DataTests"/>.
/// </summary>
internal sealed class FakeTables(IServiceProvider services) : IDataConnections
{
    private readonly ConcurrentDictionary<string, List<Dictionary<string, string?>>> _tables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Verbindung ist gerade nicht erreichbar.</summary>
    public volatile bool Down;

    /// <summary>Diese Schlüssel findet die Datenbank nicht wieder, z. B. weil sie beim Lesen gerundet wurden.</summary>
    public readonly ConcurrentDictionary<string, bool> Lost = new(StringComparer.Ordinal);

    /// <summary>Läuft vor der nächsten Änderung.</summary>
    public Action? BeforeWrite;

    /// <summary>Läuft zwischen dem Lesen und der Antwort: So lange kann ein großes Ergebnis unterwegs sein.</summary>
    public Func<Task>? AfterRead;

    /// <summary>Lesevorgänge.</summary>
    public int Reads;

    private ConnectionService Real => services.GetRequiredService<ConnectionService>();

    public void Insert(string table, params (string Column, string? Value)[] values)
    {
        var rows = _tables.GetOrAdd(table, _ => []);
        lock (rows) rows.Add(values.ToDictionary(v => v.Column, v => v.Value, StringComparer.OrdinalIgnoreCase));
    }

    public void Remove(string table, string column, string value)
    {
        var rows = _tables.GetOrAdd(table, _ => []);
        lock (rows) rows.RemoveAll(r => r[column] == value);
    }

    public IReadOnlyList<Dictionary<string, string?>> Rows(string table)
    {
        var rows = _tables.GetOrAdd(table, _ => []);
        lock (rows) return [.. rows.Select(r => new Dictionary<string, string?>(r, StringComparer.OrdinalIgnoreCase))];
    }

    public async Task<DataRows> ReadAsync(string connectionId, DataQuery query, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Reads);
        if (Down) throw VariablesErrors.ConnectionFailed.Error();
        var rows = Rows(query.Table!).Where(r => query.Where.All(w => w.Comparison == DataComparison.Equal ? (r[w.Column] ?? "") == w.Value : Number(r[w.Column]) > Number(w.Value)));
        if (query.OrderBy is { } order) rows = query.Descending ? rows.OrderByDescending(r => Number(r[order])) : rows.OrderBy(r => Number(r[order]));
        var found = rows.ToList();
        var columns = Rows(query.Table!).FirstOrDefault()?.Keys.ToList() ?? ["nr"];
        if (AfterRead is { } after) await after();
        return new DataRows([.. columns.Select(c => new ConnectionColumn(c, c is "nr" or "menge" ? DatabaseFieldType.Number : DatabaseFieldType.Text, null))], [.. found.Take(query.Limit).Select(r => (IReadOnlyList<string?>)[.. columns.Select(c => r[c])])], found.Count > query.Limit);
    }

    public Task<int> WriteAsync(string connectionId, DataWrite write, CancellationToken ct = default)
    {
        if (Down) throw VariablesErrors.ConnectionFailed.Error();
        Interlocked.Exchange(ref BeforeWrite, null)?.Invoke();
        var rows = _tables.GetOrAdd(write.Table, _ => []);
        lock (rows)
        {
            if (write.Kind == DataWriteKind.Insert)
            {
                rows.Add(write.Values.ToDictionary(v => v.Key, v => (string?)v.Value, StringComparer.OrdinalIgnoreCase));
                return Task.FromResult(1);
            }
            var hit = rows.Where(r => write.Key.All(k => r[k.Key] == k.Value && !Lost.ContainsKey(k.Value))).ToList();
            if (write.Single && hit.Count != 1) return Task.FromResult(hit.Count);
            foreach (var row in hit)
            {
                if (write.Kind == DataWriteKind.Delete) rows.Remove(row);
                else foreach (var (column, value) in write.Values) row[column] = value;
            }
            return Task.FromResult(hit.Count);
        }
    }

    public Task<int> CountAsync(string connectionId, string table, IReadOnlyDictionary<string, string> key, CancellationToken ct = default) =>
        Down ? throw VariablesErrors.ConnectionFailed.Error() : Task.FromResult(Rows(table).Count(r => key.All(k => r[k.Key] == k.Value && !Lost.ContainsKey(k.Value))));

    public Task<IReadOnlyDictionary<string, DataConnectionInfo>> FindAsync(IReadOnlyCollection<string> idsOrNames, CancellationToken ct = default) => Real.FindAsync(idsOrNames, ct);

    public Task<IDataConnectionScope> OpenAsync(IReadOnlyCollection<string> connectionIds, int maxRecords, CancellationToken ct = default) => Real.OpenAsync(connectionIds, maxRecords, ct);

    private static decimal Number(string? text) => decimal.TryParse(text, CultureInfo.InvariantCulture, out var number) ? number : 0;
}
