// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Clients;

/// <summary>Modul <c>clients</c>: Netzlaufwerk (WebDAV), Auskünfte für verbundene Programme und Beobachten.</summary>
public sealed class ClientsModule : IModule
{
    /// <inheritdoc/>
    public string Name => "clients";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton<DriveScratch>();
        services.AddSingleton<DriveRefusals>();
        services.AddSingleton<DriveLocks>();
        services.AddSingleton<DriveService>();
        services.AddSingleton<ClientService>();
        services.AddSingleton<WatchService>();

        services.AddScheduledTask<DriveTask>();
        services.AddScheduledTask<WatchMailTask>();
        services.AddRestoreCleanup<ClientsRestoreCleanup>();
        services.AddNoticeSource<WatchNotices>();
        services.AddEventTopic(DriveRefusals.Topic);
        services.AddContentReference("clients_scratch", "content_sha256");

        services.AddSettings(new SettingsSection<DriveSettings>("clients.drive", Permissions.OperationsSettings).Flag(s => s.Enabled).Integer(s => s.MergeMinutes, 0, 240, "minutes"));
        services.AddSettings(new SettingsSection<ProgramRules>("clients.programs", Permissions.OperationsSettings)
            .Text(s => s.MinimumPlakette, required: false, max: 40, check: v => ProgramRules.Parse(v) is null ? "clients.versionInvalid" : null)
            .Text(s => s.Message, required: false, max: 500));
    }
}

/// <summary>Beendet liegen gebliebene Sperren und räumt Vorübergehendes weg.</summary>
internal sealed class DriveTask(Db db, DriveLocks locks, Clock clock) : IScheduledTask
{
    public string Name => "clients.drive";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public async Task RunAsync(CancellationToken ct)
    {
        await locks.ExpireAsync(ct);
        var due = await db.ReadAsync(r => r.ScalarAsync<long>("SELECT (SELECT COUNT(*) FROM clients_scratch WHERE expires_at < @now) + (SELECT COUNT(*) FROM clients_refusals WHERE at < @old)", new { now = clock.UnixMs, old = Old() }), ct);
        if (due == 0) return;
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM clients_scratch WHERE expires_at < @now", new { now = clock.UnixMs });
            await tx.ExecuteAsync("DELETE FROM clients_refusals WHERE at < @old", new { old = Old() });
            await tx.ExecuteAsync(
                """
                DELETE FROM clients_properties WHERE NOT EXISTS (SELECT 1 FROM library_files f WHERE f.id = target_id) AND NOT EXISTS (SELECT 1 FROM library_folders o WHERE o.id = target_id)
                    AND NOT EXISTS (SELECT 1 FROM clients_scratch s WHERE s.id = target_id)
                """);
        }, ct);
    }

    private DateTimeOffset Old() => clock.Now.AddDays(-30);
}

/// <summary>Nach dem Zurückspielen einer Sicherung kennt kein Programm mehr die Sperren und Hilfsdateien von damals.</summary>
internal sealed class ClientsRestoreCleanup : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        // Was gerade in Arbeit war, bleibt ausgecheckt; die Person findet es in ihrer Liste.
        await tx.ExecuteAsync("DELETE FROM clients_locks");
        await tx.ExecuteAsync("DELETE FROM clients_scratch");
        await tx.ExecuteAsync("DELETE FROM clients_refusals");
        await tx.ExecuteAsync("UPDATE clients_watches SET mail_number = COALESCE((SELECT value FROM stamps WHERE name = 'library.changes'), 0)");
    }
}
