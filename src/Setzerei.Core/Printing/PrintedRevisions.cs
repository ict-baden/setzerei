// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;

namespace Setzerei.Core.Printing;

/// <summary>
/// Eine Fassung, die ein Druckauftrag nennt, bleibt, solange es den Auftrag gibt: Sein Verlauf zeigt, was gedruckt wurde, und ein Nachdruck entsteht
/// neu aus ihr, auch wenn die Druckdaten schon gelöscht sind.
/// </summary>
internal sealed class PrintedRevisions : IRevisionUse
{
    /// <inheritdoc/>
    public async Task<IReadOnlyCollection<string>> InUseAsync(DbSession session, IReadOnlyCollection<string> revisionIds) =>
        [.. await session.QueryAsync<string>(
            "SELECT DISTINCT revision_id FROM print_jobs WHERE file_id IN (SELECT file_id FROM library_revisions WHERE id {IN ids}) AND revision_id {IN ids}", new { ids = JsonList.Of(revisionIds) })];
}
