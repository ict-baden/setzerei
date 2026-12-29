// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Reports;

/// <summary>Modul <c>reports</c>: Tageszahlen, Auswertungen, Übersicht, Archiv.</summary>
public sealed class ReportsModule : IModule
{
    /// <inheritdoc/>
    public string Name => "reports";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton<DailyNumbers>();
        services.AddSingleton<IHistoryNumbers>(sp => sp.GetRequiredService<DailyNumbers>());
        services.AddSingleton<ReportService>();
        services.AddSingleton<PrinterUseService>();
        services.AddSingleton<OverviewService>();
        services.AddSingleton<ArchiveService>();
        services.AddScheduledTask<ArchiveLoadTask>();
        services.AddRestoreCleanup<ArchiveRestoreCleanup>();
    }
}

/// <summary>
/// Tageszahlen: je Tag und Kombination der Merkmale eine Zeile. Sie bleiben, wenn der Verlauf gelöscht oder ausgelagert wird. <c>id</c> ist die
/// Prüfsumme über Tag und Merkmale; <c>day</c> zählt Tage seit dem 1.1.0001 (<see cref="DateOnly.DayNumber"/>) in der Zeitzone des Servers.
/// </summary>
public sealed class M001Reports() : Migration("reports", 1, "reports", """
    CREATE TABLE report_daily (
        id               TEXT    NOT NULL PRIMARY KEY,
        day              INTEGER NOT NULL,
        template         TEXT,
        template_name    TEXT,
        printer          TEXT,
        printer_name     TEXT,
        printer_group_id TEXT,
        person_kind      TEXT,
        person           TEXT,
        person_name      TEXT,
        source           TEXT    NOT NULL,
        origin           TEXT,
        origin_name      TEXT,
        computer         TEXT,
        material         TEXT,
        labels           BIGINT  NOT NULL,
        jobs             BIGINT  NOT NULL,
        errors           BIGINT  NOT NULL
    );
    CREATE INDEX ix_report_daily_day ON report_daily (day, printer_group_id);

    CREATE TABLE report_errors (
        id               TEXT    NOT NULL PRIMARY KEY,
        day              INTEGER NOT NULL,
        type             TEXT    NOT NULL,
        error            TEXT,
        source           TEXT    NOT NULL,
        template         TEXT,
        template_name    TEXT,
        printer          TEXT,
        printer_name     TEXT,
        printer_group_id TEXT,
        computer         TEXT,
        errors           BIGINT  NOT NULL
    );
    CREATE INDEX ix_report_errors_day ON report_errors (day, printer_group_id);

    CREATE TABLE report_archives (
        id          TEXT    NOT NULL PRIMARY KEY,
        name        TEXT    NOT NULL,
        folder      TEXT    NOT NULL,
        status      TEXT    NOT NULL,
        started_at  BIGINT  NOT NULL,
        finished_at BIGINT,
        started_by  TEXT    NOT NULL,
        node        TEXT    NOT NULL,
        from_at     BIGINT,
        to_at       BIGINT,
        jobs        BIGINT  NOT NULL,
        events      BIGINT  NOT NULL,
        size        BIGINT  NOT NULL,
        sha256      TEXT,
        error       TEXT,
        loaded      TEXT    NOT NULL,
        loaded_at   BIGINT,
        loaded_by   TEXT
    );
    CREATE INDEX ix_report_archives_started ON report_archives (started_at, id);
    """);
