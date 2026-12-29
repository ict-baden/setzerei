// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Variables;

/// <summary>Themen der Ereignisse dieses Moduls.</summary>
public static class VariablesTopics
{
    /// <summary>Globale Variablen: <c>{ id, change: created | updated | value | deleted }</c>.</summary>
    public const string Variables = "variables";

    /// <summary>Datenverbindungen.</summary>
    public const string Connections = "variables.connections";

    /// <summary>Ersetzungen.</summary>
    public const string Replacements = "variables.replacements";
}

/// <summary>Verlauf der Werte (Einstellung <c>variables.values</c>).</summary>
public sealed record VariableSettings
{
    /// <summary>So lange bleibt der Verlauf der Wertänderungen; 0 = unbegrenzt.</summary>
    public int HistoryDays { get; init; } = 180;
}

/// <summary>Grenzen beim Lesen von Datenverbindungen (Einstellung <c>variables.connections</c>).</summary>
public sealed record ConnectionSettings
{
    /// <summary>Zeitlimit, wenn die Verbindung keines nennt.</summary>
    public int TimeoutSeconds { get; init; } = 15;

    /// <summary>Größte Datendatei.</summary>
    public int MaxFileMegabytes { get; init; } = 64;
}

/// <summary>Fehler des Moduls <c>variables</c> (6000–6099).</summary>
public static class VariablesErrors
{
    /// <summary>Die globale Variable gibt es nicht.</summary>
    public static readonly ErrorCode VariableUnknown = new(404, "SET-6000", "variables.unknown");

    /// <summary>Der Wert passt nicht zu den Regeln der Variablen.</summary>
    public static readonly ErrorCode ValueInvalid = new(422, "SET-6001", "variables.valueInvalid");

    /// <summary>Der Zähler hat seine letzte Nummer vergeben.</summary>
    public static readonly ErrorCode CounterExhausted = new(409, "SET-6002", "variables.counterExhausted");

    /// <summary>So viele Nummern hat der Zähler nicht mehr.</summary>
    public static readonly ErrorCode CounterTooShort = new(409, "SET-6003", "variables.counterTooShort");

    /// <summary>Der Wert wurde inzwischen von anderer Stelle geändert.</summary>
    public static readonly ErrorCode ValueChanged = new(409, "SET-6004", "variables.valueChanged");

    /// <summary>Die Datei enthält keine globalen Variablen.</summary>
    public static readonly ErrorCode FileInvalid = new(422, "SET-6006", "variables.fileInvalid");

    /// <summary>Die Datenverbindung gibt es nicht oder sie ist ausgeschaltet.</summary>
    public static readonly ErrorCode ConnectionUnknown = new(404, "SET-6020", "variables.connectionUnknown");

    /// <summary>Für die Umgebung dieses Servers ist kein Ziel eingetragen.</summary>
    public static readonly ErrorCode ConnectionNoTarget = new(409, "SET-6021", "variables.connectionNoTarget");

    /// <summary>Verbinden oder Lesen gescheitert; <c>reason</c> nennt den Grund.</summary>
    public static readonly ErrorCode ConnectionFailed = new(422, "SET-6022", "variables.connectionFailed");

    /// <summary>Die Vorlage greift auf Daten zu, die keine Datenverbindung des Servers sind.</summary>
    public static readonly ErrorCode SourceNotAllowed = new(422, "SET-6023", "variables.sourceNotAllowed");

    /// <summary>Die Vorlage enthält eine eigene SQL-Abfrage; die Verbindung erlaubt keine.</summary>
    public static readonly ErrorCode QueryNotAllowed = new(422, "SET-6024", "variables.queryNotAllowed");

    /// <summary>Die Datendatei fehlt in der Ablage.</summary>
    public static readonly ErrorCode DataFileMissing = new(409, "SET-6025", "variables.dataFileMissing");

    /// <summary>Eine Ersetzung führt die Verbindung zu einem anderen Ziel als dem, für das ihr Kennwort eingegeben wurde.</summary>
    public static readonly ErrorCode TargetMoved = new(409, "SET-6026", "variables.targetMoved");

    /// <summary>Die Verbindung erlaubt kein Schreiben oder liest aus einer Datei der Ablage.</summary>
    public static readonly ErrorCode WritesNotAllowed = new(422, "SET-6027", "variables.writesNotAllowed");

    /// <summary>Die Tabelle hat diese Spalte nicht.</summary>
    public static readonly ErrorCode ColumnMissing = new(422, "SET-6028", "variables.columnMissing");

    /// <summary>Der Wert passt nicht zum Datentyp der Spalte.</summary>
    public static readonly ErrorCode ColumnValue = new(422, "SET-6029", "variables.columnValue");

    /// <summary>Die Tabelle der Ersetzungen gibt es nicht oder sie ist ausgeschaltet.</summary>
    public static readonly ErrorCode ReplacementsUnknown = new(404, "SET-6030", "variables.replacementsUnknown");

    /// <summary>Ersetzungen für Verbindungsangaben lassen sich nicht ausprobieren, weil das Ergebnis geheim ist.</summary>
    public static readonly ErrorCode ReplacementsSecret = new(409, "SET-6031", "variables.replacementsSecret");
}

/// <summary>Modul <c>variables</c>: globale Variablen, Datenverbindungen, Ersetzungen.</summary>
public sealed class VariablesModule : IModule
{
    /// <inheritdoc/>
    public string Name => "variables";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton<GlobalVariableService>();
        services.AddSingleton<IGlobalVariables>(sp => sp.GetRequiredService<GlobalVariableService>());
        services.AddSingleton<ReplacementService>();
        services.AddSingleton<IReplacements>(sp => sp.GetRequiredService<ReplacementService>());
        services.AddSingleton<ConnectionService>();
        services.AddSingleton<IDataConnections>(sp => sp.GetRequiredService<ConnectionService>());

        services.AddSingleton<IUsageSource, ConnectionUsage>();

        services.AddScheduledTask<ValueHistoryCleanupTask>();
        services.AddRestoreCleanup<CounterRestoreCleanup>();
        services.AddNoticeSource<VariableNotices>();
        services.AddSecretColumn("variables_connection_targets", "password");
        services.AddSecretColumn("variables_replacement_entries", "secret");
        services.AddEventTopic(VariablesTopics.Variables, Permissions.VariablesView);
        services.AddEventTopic(VariablesTopics.Connections, Permissions.VariablesView);
        services.AddEventTopic(VariablesTopics.Replacements, Permissions.VariablesView);

        services.AddSettings(new SettingsSection<VariableSettings>("variables.values", Permissions.VariablesManage)
            .Integer(s => s.HistoryDays, 0, 3650, "days"));
        services.AddSettings(new SettingsSection<ConnectionSettings>("variables.connections", Permissions.VariablesConnections)
            .Integer(s => s.TimeoutSeconds, 1, 120, "seconds")
            .Integer(s => s.MaxFileMegabytes, 1, 256, "megabytes"));
    }
}

/// <summary>Räumt den Verlauf der Wertänderungen auf.</summary>
internal sealed class ValueHistoryCleanupTask(Db db, ISettings settings, Clock clock) : IScheduledTask
{
    public string Name => "variables.values.cleanup";

    public TimeSpan Interval => TimeSpan.FromHours(6);

    public async Task RunAsync(CancellationToken ct)
    {
        var days = (await settings.GetAsync<VariableSettings>(ct)).HistoryDays;
        if (days == 0) return;
        var old = clock.Now.AddDays(-days);
        int deleted;
        do
        {
            // In Portionen, damit der Druck zwischendurch zählen kann
            deleted = await db.WriteAsync(tx => tx.ExecuteAsync(
                "DELETE FROM variables_values WHERE id IN (SELECT id FROM variables_values WHERE changed_at < @old ORDER BY changed_at, id LIMIT 5000)", new { old }), ct);
        }
        while (deleted == 5000);
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung stehen Zähler auf einem alten Stand; die seither vergebenen Nummern kämen ein zweites Mal. Der
/// Server kann nicht wissen, wie weit gezählt wurde, also weist er darauf hin. Das gilt auch für Vorlagen, die ihren letzten Wert selbst merken.
/// </summary>
internal sealed class CounterRestoreCleanup(Clock clock) : IRestoreCleanup
{
    internal const string RestoredAt = "variables.restoredAt";

    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        if (await tx.ScalarAsync<long>("SELECT (SELECT COUNT(*) FROM variables_globals WHERE kind = 'counter') + (SELECT COUNT(*) FROM print_remembered WHERE items <> '{}')") > 0)
        {
            await ServerValues.SetAsync(tx, RestoredAt, clock.UnixMs.ToString(CultureInfo.InvariantCulture), clock);
        }
    }
}

/// <summary>Hinweise zu erschöpften und nach einer Wiederherstellung zurückgesetzten Zählern.</summary>
internal sealed class VariableNotices(Db db, ILibrary library) : INoticeSource
{
    private const string Page = "#/daten/variablen";
    private const int MaxNames = 10;

    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.VariablesManage)) return [];
        var (restored, counters, exhausted) = await db.ReadAsync(async r => (
            await ServerValues.GetAsync(r, CounterRestoreCleanup.RestoredAt),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM variables_globals WHERE kind = 'counter'"),
            await r.QueryAsync<string>("SELECT name FROM variables_globals WHERE exhausted = 1 ORDER BY name_key LIMIT 20")), ct);
        var notices = new List<Notice>();
        if (restored is not null)
        {
            var at = long.Parse(restored, CultureInfo.InvariantCulture);
            var since = DateTimeOffset.FromUnixTimeMilliseconds(at);
            if (counters > 0) notices.Add(new Notice($"variables.restored.{restored}", NoticeSeverity.Warning, "variables.notice.restored") { Link = Page, Since = since });
            if (await TemplatesAsync(context.Access, at, ct) is { Count: > 0 } templates)
            {
                var names = templates.Where(t => context.Access.HasFolder(t.FolderId, FolderRight.Read)).Select(t => t.Path).Order(StringComparer.CurrentCultureIgnoreCase).Take(MaxNames).ToList();
                if (names.Count < templates.Count) names.Add("…");
                notices.Add(new Notice($"variables.restoredTemplates.{restored}", NoticeSeverity.Warning, "variables.notice.restoredTemplates")
                {
                    Args = new Dictionary<string, object?> { ["count"] = templates.Count, ["names"] = string.Join(", ", names) }, Link = "#/ablage", Since = since,
                });
            }
        }
        if (exhausted.Count > 0)
        {
            notices.Add(new Notice($"variables.exhausted.{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', exhausted))))[..12]}", NoticeSeverity.Warning, "variables.notice.exhausted")
            {
                Args = new Dictionary<string, object?> { ["names"] = string.Join(", ", exhausted) }, Link = Page,
            });
        }
        return notices;
    }

    /// <summary>Vorlagen mit gemerkten Werten, aus denen seit dem Zurückspielen noch nicht wieder gedruckt wurde.</summary>
    private async Task<IReadOnlyList<LibraryFileRef>> TemplatesAsync(IAccess access, long restored, CancellationToken ct)
    {
        var ids = await db.ReadAsync(r => r.QueryAsync<string>("SELECT file_id FROM print_remembered WHERE items <> '{}' AND updated_at <= @restored ORDER BY file_id", new { restored }), ct);
        return ids.Count == 0 ? [] : [.. (await library.GetAsync([.. ids], ct)).Values];
    }
}
