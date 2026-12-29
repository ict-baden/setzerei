// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.Computers;

/// <summary>Verbindung der Computer (Einstellung <c>computers.connection</c>).</summary>
public sealed record ComputerSettings
{
    /// <summary>Meldet sich ein Computer so lange nicht, gilt er als getrennt.</summary>
    public int OfflineSeconds { get; init; } = 60;

    /// <summary>Computer ohne Drucker, die so viele Tage nicht verbunden waren, entfernt der Server; 0 heißt nie.</summary>
    public int UnusedDays { get; init; }
}

/// <summary>Modul <c>computers</c>: Standorte und Computer, an denen ein Agent Drucker anspricht.</summary>
public sealed class ComputersModule : IModule
{
    /// <summary>Thema der Live-Meldungen; jede Meldung ist auf die Druckergruppe des Computers beschränkt.</summary>
    internal const string Topic = "computers";

    /// <inheritdoc/>
    public string Name => "computers";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.TryAddSingleton(new ComputerTimes());
        services.AddSingleton<ComputerSignals>();
        services.AddSingleton<ComputerService>();
        services.AddSingleton<SiteService>();
        services.AddSingleton<AgentService>();
        services.AddSingleton<ComputerTransport>();
        services.AddSingleton<IRemotePrintTransport>(sp => sp.GetRequiredService<ComputerTransport>());
        services.AddSingleton<IComputerAccess>(sp => sp.GetRequiredService<ComputerTransport>());
        services.AddHostedService<ComputerWatcher>();

        services.AddStartupStep<ComputerStartGrace>();
        services.AddRestoreCleanup<ComputerRestoreCleanup>();
        services.AddScheduledTask<ComputerCleanupTask>();
        services.AddNoticeSource<ComputerNotices>();
        services.AddMetricSource<ComputerMetrics>();
        services.AddEventTopic(Topic);
        services.AddSettings(new SettingsSection<ComputerSettings>("computers.connection", Permissions.PrintersComputers).Integer(s => s.OfflineSeconds, 30, 3600, "seconds")
            .Integer(s => s.UnusedDays, 0, 3650, "days"));
    }
}

/// <summary>Fristen des Weges über Computer; Tests setzen kürzere.</summary>
internal sealed record ComputerTimes
{
    /// <summary>So lange bleibt eine Anfrage nach Arbeit offen.</summary>
    public TimeSpan Hold { get; init; } = AgentProtocol.Hold;

    /// <summary>So oft wird in der Datenbank nachgesehen, falls ein Signal verloren ging.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>So lange darf der Agent brauchen, um sich zu einem neuen Auftrag zu melden.</summary>
    public TimeSpan PickUp { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>So lange nach dem letzten Lebenszeichen wird noch auf das Ergebnis einer begonnenen Übertragung gewartet, danach ist sie unklar.</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Antwortzeit einer Abfrage, zusätzlich zu der Frist, die der Agent selbst bekommt.</summary>
    public TimeSpan Answer { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Meldet sich ein Schlüssel von zwei Rechnern, behält ihn der erste, bis er so lange nach Ablauf seiner Frist schweigt.</summary>
    public TimeSpan Exclusive { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Will ein neuer Start desselben Computers übernehmen, darf sich der bisherige so lange noch melden. Tut er es, war es kein Neustart,
    /// sondern ein zweiter Rechner. Kürzer als eine offene Anfrage, länger als ihr Abstand auf einer langsamen Leitung.
    /// </summary>
    public TimeSpan Challenge { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>So lange wartet der Sender, ohne dass der Agent mit dem Drucker verbunden ist oder mit den Druckdaten vorankommt.</summary>
    public TimeSpan Stalled { get; init; } = TimeSpan.FromMinutes(3);
}

/// <summary>Standorte, Computer, Einmalcodes, gemeldete Warteschlangen, Aufträge an Agenten; Drucker an einem Computer.</summary>
public sealed class M001Computers() : Migration("computers", 1, "computers", """
    CREATE TABLE sites (
        id          TEXT    NOT NULL PRIMARY KEY,
        name        TEXT    NOT NULL,
        name_key    TEXT    NOT NULL,
        description TEXT,
        address     TEXT,
        contact     TEXT,
        created_at  BIGINT  NOT NULL,
        created_by  TEXT    NOT NULL,
        updated_at  BIGINT  NOT NULL,
        updated_by  TEXT    NOT NULL,
        version     INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_sites_name_key ON sites (name_key);

    CREATE TABLE computers (
        id               TEXT    NOT NULL PRIMARY KEY,
        name             TEXT    NOT NULL,
        name_key         TEXT    NOT NULL,
        description      TEXT,
        site_id          TEXT    REFERENCES sites (id),
        group_id         TEXT    REFERENCES printer_groups (id),
        blocked          INTEGER NOT NULL,
        key_hash         TEXT,
        enrolled_at      BIGINT,
        machine          TEXT,
        system           TEXT,
        address          TEXT,
        agent_version    TEXT,
        protocol         INTEGER,
        outdated         INTEGER NOT NULL,
        boot_id          TEXT,
        epoch            BIGINT  NOT NULL,
        poll_id          TEXT,
        online           INTEGER NOT NULL,
        offline_reported INTEGER NOT NULL,
        state_since      BIGINT,
        seen_at          BIGINT,
        seen_until       BIGINT  NOT NULL,
        conflict_at      BIGINT,
        inventory_wanted INTEGER NOT NULL,
        inventory_at     BIGINT,
        queue_problem    TEXT,
        hidden_queues    INTEGER NOT NULL,
        networks         TEXT    NOT NULL,
        ports            TEXT    NOT NULL,
        created_at       BIGINT  NOT NULL,
        created_by       TEXT    NOT NULL,
        updated_at       BIGINT  NOT NULL,
        updated_by       TEXT    NOT NULL,
        version          INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_computers_name_key ON computers (name_key);
    CREATE UNIQUE INDEX ux_computers_key_hash ON computers (key_hash);
    CREATE INDEX ix_computers_site ON computers (site_id);
    CREATE INDEX ix_computers_group ON computers (group_id);

    CREATE TABLE computer_codes (
        code_hash   TEXT   NOT NULL PRIMARY KEY,
        computer_id TEXT   NOT NULL REFERENCES computers (id) ON DELETE CASCADE,
        created_at  BIGINT NOT NULL,
        expires_at  BIGINT NOT NULL
    );
    CREATE INDEX ix_computer_codes_computer ON computer_codes (computer_id);

    CREATE TABLE computer_queues (
        id             TEXT    NOT NULL PRIMARY KEY,
        computer_id    TEXT    NOT NULL REFERENCES computers (id) ON DELETE CASCADE,
        name           TEXT    NOT NULL,
        name_key       TEXT    NOT NULL,
        is_default     INTEGER NOT NULL,
        driver         TEXT,
        driver_version TEXT,
        port           TEXT,
        model          TEXT,
        first_seen_at  BIGINT  NOT NULL
    );
    CREATE UNIQUE INDEX ux_computer_queues ON computer_queues (computer_id, name_key);

    CREATE TABLE computer_orders (
        id          TEXT    NOT NULL PRIMARY KEY,
        computer_id TEXT    NOT NULL REFERENCES computers (id) ON DELETE CASCADE,
        kind        TEXT    NOT NULL,
        state       TEXT    NOT NULL,
        printer_id  TEXT,
        job_id      TEXT,
        request     TEXT    NOT NULL,
        data_sha256 TEXT,
        created_at  BIGINT  NOT NULL,
        seen_at     BIGINT  NOT NULL,
        released_at BIGINT,
        handed_at   BIGINT,
        finished_at BIGINT,
        started     INTEGER NOT NULL,
        error       TEXT,
        answer      TEXT
    );
    CREATE INDEX ix_computer_orders_open ON computer_orders (computer_id, state);
    CREATE INDEX ix_computer_orders_job ON computer_orders (job_id);
    CREATE INDEX ix_computer_orders_created ON computer_orders (created_at);

    ALTER TABLE printers ADD COLUMN computer_id TEXT REFERENCES computers (id);
    CREATE INDEX ix_printers_computer ON printers (computer_id);
    """);

/// <summary>
/// Ablösung eines Laufs nur nach Rückfrage (<c>rival_…</c>, <c>alive_at</c>), Reihenfolge der Anfragen, Beginn der Überwachung; an Aufträgen,
/// welcher Lauf sie bekam und wie weit die Druckdaten sind.
/// </summary>
public sealed class M002ComputerRuns() : Migration("computers", 2, "computer runs", """
    ALTER TABLE computers ADD COLUMN poll_number BIGINT NOT NULL DEFAULT 0;
    ALTER TABLE computers ADD COLUMN alive_at BIGINT NOT NULL DEFAULT 0;
    ALTER TABLE computers ADD COLUMN rival_id TEXT;
    ALTER TABLE computers ADD COLUMN rival_at BIGINT NOT NULL DEFAULT 0;
    ALTER TABLE computers ADD COLUMN expected_at BIGINT NOT NULL DEFAULT 0;
    ALTER TABLE computer_orders ADD COLUMN boot_id TEXT;
    ALTER TABLE computer_orders ADD COLUMN loaded BIGINT;
    ALTER TABLE computer_orders ADD COLUMN loaded_at BIGINT;
    """);

/// <summary>Fehler des Moduls <c>computers</c>.</summary>
public static class ComputerErrors
{
    /// <summary>Diesen Schlüssel gibt es nicht oder nicht mehr; der Computer muss neu verbunden werden.</summary>
    public static readonly ErrorCode KeyInvalid = new(401, "SET-3100", "computers.keyInvalid");

    /// <summary>Der Computer ist gesperrt.</summary>
    public static readonly ErrorCode Blocked = new(403, "SET-3101", "computers.blocked");

    /// <summary>Ein anderer Rechner benutzt denselben Schlüssel gerade.</summary>
    public static readonly ErrorCode InUseElsewhere = new(409, "SET-3102", "computers.inUseElsewhere");

    /// <summary>Der Einmalcode ist falsch, abgelaufen oder verbraucht.</summary>
    public static readonly ErrorCode CodeUnknown = new(404, "SET-3103", "computers.codeUnknown");

    /// <summary>Agent und Server haben keine gemeinsame Fassung des Protokolls.</summary>
    public static readonly ErrorCode AgentOutdated = new(426, "SET-3104", "computers.agentOutdated");

    /// <summary>An dem Computer hängen noch Drucker.</summary>
    public static readonly ErrorCode HasPrinters = new(409, "SET-3105", "computers.hasPrinters");

    /// <summary>Zu dem Standort gehören noch Computer.</summary>
    public static readonly ErrorCode SiteInUse = new(409, "SET-3106", "computers.siteInUse");

    /// <summary>Der Computer ist nicht verbunden.</summary>
    public static readonly ErrorCode Offline = new(409, "SET-3107", "computers.offline");

    /// <summary>Der Computer hat nicht rechtzeitig geantwortet.</summary>
    public static readonly ErrorCode NoAnswer = new(504, "SET-3108", "computers.noAnswer");

    /// <summary>Für einen gesperrten Computer gibt es keinen Einmalcode.</summary>
    public static readonly ErrorCode Locked = new(409, "SET-3109", "computers.locked");

    /// <summary>Ein verbundener Computer lässt sich nicht löschen.</summary>
    public static readonly ErrorCode StillConnected = new(409, "SET-3110", "computers.stillConnected");
}
