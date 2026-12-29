// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Zustandsabfrage der Drucker (Einstellung <c>printers.monitoring</c>).</summary>
public sealed record PrinterMonitoringSettings
{
    /// <summary>Drucker regelmäßig abfragen.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Abstand zwischen zwei Abfragen desselben Druckers in Sekunden.</summary>
    public int IntervalSeconds { get; init; } = 30;

    /// <summary>So lange auf eine Antwort warten, in Sekunden.</summary>
    public int TimeoutSeconds { get; init; } = 3;

    /// <summary>Größter Abstand bei einem nicht erreichbaren Drucker in Sekunden.</summary>
    public int OfflineIntervalSeconds { get; init; } = 300;

    /// <summary>So lange bleiben Zustandswechsel gespeichert, in Tagen.</summary>
    public int HistoryDays { get; init; } = 90;
}

/// <summary>Druckersuche (Einstellung <c>printers.discovery</c>).</summary>
public sealed record PrinterDiscoverySettings
{
    /// <summary>Netze, die durchsucht werden dürfen; leer = keine Suche.</summary>
    public IReadOnlyList<string> Networks { get; init; } = [];

    /// <summary>Ports, an denen Drucker Daten annehmen.</summary>
    public IReadOnlyList<string> Ports { get; init; } = ["9100"];

    /// <summary>Gefundene Geräte über SNMP nach Hersteller und Modell fragen.</summary>
    public bool UseSnmp { get; init; } = true;

    /// <summary>SNMP-Community zum Lesen.</summary>
    public string SnmpCommunity { get; init; } = "public";
}

/// <summary>Modul <c>printers</c>: Drucker, Gruppen, Druckprofile, Zustand, Suche.</summary>
public sealed class PrintersModule : IModule
{
    /// <summary>Thema der Live-Meldungen; jede Meldung ist auf die Druckergruppe beschränkt.</summary>
    internal const string Topic = "printers";

    /// <inheritdoc/>
    public string Name => "printers";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton<PrinterStore>();
        services.AddSingleton<PrinterCatalog>();
        services.AddSingleton<PrinterService>();
        services.AddSingleton<IPrinterControl>(sp => sp.GetRequiredService<PrinterService>());
        services.AddSingleton<PrinterUsage>();
        services.AddSingleton<PrinterGroupService>();
        services.AddSingleton<PrintProfileService>();
        services.AddSingleton<PrinterDirectory>();
        services.AddSingleton<IPrinterDirectory>(sp => sp.GetRequiredService<PrinterDirectory>());
        services.AddSingleton<IHierarchySource, PrinterGroupTree>();
        services.AddSingleton<PrinterProbe>();
        services.AddSingleton<PrinterStatusService>();
        services.AddSingleton<IPrinterStatusSource>(sp => sp.GetRequiredService<PrinterStatusService>());
        services.AddSingleton<PrinterMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<PrinterMonitor>());
        services.AddSingleton<PrinterDiscoveryService>();
        services.AddSingleton<PrinterImport>();

        services.AddEventTopic(Topic);
        services.AddScheduledTask<PrinterHistoryCleanup>();
        services.AddMetricSource<PrinterMetrics>();
        services.AddRestoreCleanup<PrinterRestoreCleanup>();

        services.AddSettings(new SettingsSection<PrinterMonitoringSettings>("printers.monitoring", Permissions.PrintersManage)
            .Flag(s => s.Enabled)
            .Integer(s => s.IntervalSeconds, 5, 3600, "seconds")
            .Integer(s => s.TimeoutSeconds, 1, 30, "seconds")
            .Integer(s => s.OfflineIntervalSeconds, 5, 3600, "seconds")
            .Integer(s => s.HistoryDays, 1, 3650, "days"));
        services.AddSettings(new SettingsSection<PrinterDiscoverySettings>("printers.discovery", Permissions.PrintersManage)
            .List(s => s.Networks, 50, n => NetworkSearch.IsSearchable(n) ? null : "printers.networkInvalid")
            .List(s => s.Ports, 5, p => PrinterDiscoveryService.IsPort(p) ? null : "printers.portInvalid")
            .Flag(s => s.UseSnmp)
            .Text(s => s.SnmpCommunity, max: 60));
    }
}

/// <summary>Drucker, Gruppen, Druckprofile, Zustand.</summary>
public sealed class M001Printers() : Migration("printers", 1, "printers", """
    CREATE TABLE printer_groups (
        id          TEXT    NOT NULL PRIMARY KEY,
        parent_id   TEXT    REFERENCES printer_groups (id),
        name        TEXT    NOT NULL,
        name_key    TEXT    NOT NULL,
        description TEXT,
        created_at  BIGINT  NOT NULL,
        created_by  TEXT    NOT NULL,
        updated_at  BIGINT  NOT NULL,
        updated_by  TEXT    NOT NULL,
        version     INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_printer_groups_name_key ON printer_groups (COALESCE(parent_id, ''), name_key);
    CREATE INDEX ix_printer_groups_parent ON printer_groups (parent_id);

    CREATE TABLE printer_profiles (
        id          TEXT    NOT NULL PRIMARY KEY,
        name        TEXT    NOT NULL,
        name_key    TEXT    NOT NULL,
        description TEXT,
        language    TEXT,
        settings    TEXT    NOT NULL,
        created_at  BIGINT  NOT NULL,
        created_by  TEXT    NOT NULL,
        updated_at  BIGINT  NOT NULL,
        updated_by  TEXT    NOT NULL,
        version     INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_printer_profiles_name_key ON printer_profiles (name_key);

    CREATE TABLE printers (
        id                 TEXT    NOT NULL PRIMARY KEY,
        name               TEXT    NOT NULL,
        name_key           TEXT    NOT NULL,
        description        TEXT,
        location           TEXT,
        group_id           TEXT    REFERENCES printer_groups (id),
        connection         TEXT    NOT NULL,
        address            TEXT    NOT NULL,
        address_key        TEXT,
        certificate_sha256 TEXT,
        language           TEXT    NOT NULL,
        device_profile     TEXT,
        manufacturer       TEXT,
        model              TEXT,
        dpi                INTEGER NOT NULL,
        heads              INTEGER NOT NULL,
        head_width_mm      DOUBLE PRECISION,
        fonts              TEXT    NOT NULL,
        enabled            INTEGER NOT NULL,
        held               INTEGER NOT NULL,
        redirect_to_id     TEXT    REFERENCES printers (id),
        control_reason     TEXT,
        controlled_at      BIGINT,
        controlled_by      TEXT,
        blocked_automation INTEGER NOT NULL,
        group_mode         TEXT    NOT NULL,
        settings_source    TEXT    NOT NULL,
        settings           TEXT    NOT NULL,
        print_profile_id   TEXT    REFERENCES printer_profiles (id),
        loaded_media       TEXT,
        created_at         BIGINT  NOT NULL,
        created_by         TEXT    NOT NULL,
        updated_at         BIGINT  NOT NULL,
        updated_by         TEXT    NOT NULL,
        version            INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_printers_name_key ON printers (name_key);
    CREATE UNIQUE INDEX ux_printers_address_key ON printers (address_key);
    CREATE INDEX ix_printers_group ON printers (group_id);
    CREATE INDEX ix_printers_redirect ON printers (redirect_to_id);
    CREATE INDEX ix_printers_profile ON printers (print_profile_id);

    CREATE TABLE printer_members (
        pool_id   TEXT    NOT NULL REFERENCES printers (id) ON DELETE CASCADE,
        member_id TEXT    NOT NULL REFERENCES printers (id),
        position  INTEGER NOT NULL,
        PRIMARY KEY (pool_id, member_id)
    );
    CREATE INDEX ix_printer_members_member ON printer_members (member_id);

    CREATE TABLE printer_tags (
        printer_id TEXT NOT NULL REFERENCES printers (id) ON DELETE CASCADE,
        tag        TEXT NOT NULL,
        tag_key    TEXT NOT NULL,
        PRIMARY KEY (printer_id, tag_key)
    );
    CREATE INDEX ix_printer_tags_key ON printer_tags (tag_key);

    CREATE TABLE printer_status (
        printer_id    TEXT    NOT NULL PRIMARY KEY REFERENCES printers (id) ON DELETE CASCADE,
        health        TEXT    NOT NULL,
        reasons       TEXT    NOT NULL,
        detail        TEXT,
        origin        TEXT,
        since         BIGINT,
        checked_at    BIGINT,
        next_check_at BIGINT  NOT NULL,
        failures      INTEGER NOT NULL
    );
    CREATE INDEX ix_printer_status_next ON printer_status (next_check_at);

    CREATE TABLE printer_status_changes (
        id          TEXT   NOT NULL PRIMARY KEY,
        printer_id  TEXT   NOT NULL REFERENCES printers (id) ON DELETE CASCADE,
        at          BIGINT NOT NULL,
        from_health TEXT   NOT NULL,
        to_health   TEXT   NOT NULL,
        reasons     TEXT   NOT NULL,
        detail      TEXT,
        origin      TEXT
    );
    CREATE INDEX ix_printer_status_changes ON printer_status_changes (printer_id, at);
    CREATE INDEX ix_printer_status_changes_at ON printer_status_changes (at);
    """);
