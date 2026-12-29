// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Core.Variables;

/// <summary>Datenverbindungen, die eine Datei der Ablage lesen (CSV, Excel, Access, SQLite).</summary>
internal sealed class ConnectionUsage(Db db) : IUsageSource
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<UsagePlace>> OfAsync(IReadOnlyList<UsageSubject> subjects, CancellationToken ct = default)
    {
        var files = subjects.Where(s => s.Kind == UsageKind.File).ToList();
        if (files.Count == 0) return [];
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>(
            """
            SELECT c.id, c.name, t.file_id, t.file_path FROM variables_connection_targets t JOIN variables_connections c ON c.id = t.connection_id
            WHERE t.file_id IS NOT NULL OR t.file_path IS NOT NULL
            """), ct);
        return [.. from row in rows from file in files let via = file.Id == row.FileId ? UsageVia.Direct : row.FileId is null ? file.Matches(row.FilePath) : null
            where via is not null select new UsagePlace("connection", row.Id, row.Name, via.Value) { Permission = Permissions.VariablesView }];
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? FileId { get; set; }
        public string? FilePath { get; set; }
    }
}
