// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.WebApps;

/// <summary>Web-Anwendungen: zusammengestellte Druckformulare für Bediener, Arbeitsplätze und Kurzcodes.</summary>
public sealed class WebAppsModule : IModule
{
    /// <inheritdoc/>
    public string Name => "webapps";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton<WebAppGate>();
        services.AddSingleton<WebAppChecks>();
        services.AddSingleton<WebAppService>();
        services.AddSingleton<WebAppMemberLists>();
        services.AddSingleton<WebAppCodes>();
        services.AddSingleton<WebAppLinks>();
        services.AddSingleton<StationService>();
        services.AddSingleton<WebAppRuntime>();
        services.AddSingleton<IUsageSource, WebAppUsage>();
        services.AddScheduledTask<WebAppsCleanupTask>();
        services.AddRestoreCleanup<WebAppsRestoreCleanup>();
        services.AddEventTopic(WebAppsTopics.Apps, Permissions.WebAppsView);
        services.AddEventTopic(WebAppsTopics.Stations, Permissions.WebAppsStations);
        services.AddSettings(new SettingsSection<StationSettings>("webapps.station", Permissions.WebAppsStations)
            .Integer(s => s.CodeDigits, 6, 10)
            .Text(s => s.Title, required: false, max: 100)
            .Text(s => s.Notice, required: false, max: 500, multiline: true));
    }
}

/// <summary>Räumt auf, was zu gelöschten Personen, Gruppen, Rollen und abgelaufenen Links gehört.</summary>
internal sealed class WebAppsCleanupTask(Db db, Clock clock) : IScheduledTask
{
    public string Name => "webapps.cleanup";

    public TimeSpan Interval => TimeSpan.FromHours(6);

    public Task RunAsync(CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync("DELETE FROM webapps_links WHERE expires_at < @now", new { now = clock.UnixMs });
        await tx.ExecuteAsync("DELETE FROM webapps_station_failures WHERE failed_at < @old", new { old = clock.Now.AddDays(-2) });
        await tx.ExecuteAsync("DELETE FROM webapps_codes WHERE user_id NOT IN (SELECT id FROM security_users)");
        await tx.ExecuteAsync(
            """
            DELETE FROM webapps_members WHERE (kind = 'user' AND member_id NOT IN (SELECT id FROM security_users)) OR (kind = 'group' AND member_id NOT IN (SELECT id FROM security_groups))
                OR (kind = 'role' AND member_id NOT IN (SELECT id FROM security_roles))
            """);
    }, ct);
}

/// <summary>Nach dem Zurückspielen einer Sicherung gelten keine alten Einmal-Links und Einrichtungscodes mehr.</summary>
internal sealed class WebAppsRestoreCleanup : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await tx.ExecuteAsync("DELETE FROM webapps_links");
        await tx.ExecuteAsync("DELETE FROM webapps_station_failures");
        await tx.ExecuteAsync("UPDATE webapps_stations SET pairing_hash = NULL, pairing_expires_at = NULL");
    }
}
