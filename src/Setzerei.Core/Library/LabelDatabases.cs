// SPDX-License-Identifier: MIT
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Model;
using Setzerei.Core.Data;

namespace Setzerei.Core.Library;

/// <summary>Datensätze einer Vorlage.</summary>
/// <param name="Job">Geladene Datensätze oder Fehler.</param>
/// <param name="TimedOut">Eine Abfrage lief zu lange und wurde abgebrochen.</param>
internal sealed record LoadedRecords(DatabaseJob Job, bool TimedOut);

/// <summary>Lädt die Datenbanken einer geprüften Vorlage. Vorschau und Druck gehen nur hierüber, damit jede Abfrage ein Ende hat.</summary>
internal static class LabelDatabases
{
    /// <summary>Lädt mit dem Zeitlimit der Datenverbindungen; <paramref name="ct"/> bricht auch laufende Abfragen in SQLite-Dateien ab.</summary>
    public static LoadedRecords Load(LabelDocument document, DatabaseContext context, IReadOnlyDictionary<string, string> prompts, IReadOnlyDictionary<string, long> counters, IClock time, CancellationToken ct)
    {
        var longest = document.PrimaryLabel.Databases.OfType<DatabaseSource>()
            .Select(d => context.Effective(d).Item1.Connection?.TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : context.CommandTimeout).DefaultIfEmpty(context.CommandTimeout).Max();
        using var budget = new SqliteBudget(longest, ct);
        return new LoadedRecords(DatabaseJob.Load(document, context, prompts, counters, time, null, ct), budget.Expired);
    }
}
