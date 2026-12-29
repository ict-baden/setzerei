// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Wer im Verlauf die Namen anderer Personen sieht.</summary>
public enum PersonNames
{
    /// <summary>Jeder, der den Eintrag sieht.</summary>
    Everyone,

    /// <summary>Nur wer auch die Benutzerliste sehen darf.</summary>
    UserManagers,

    /// <summary>Niemand.</summary>
    Nobody,
}

/// <summary>Was der Verlauf aufzeichnet und wer Personen darin erkennt (Einstellung <c>history.recording</c>).</summary>
public sealed record HistoryRecordingSettings
{
    /// <summary>Gedruckte Werte aufheben.</summary>
    public bool RecordValues { get; init; } = true;

    /// <summary>Felder, deren Werte nie aufgehoben werden; <c>*</c> am Anfang oder Ende steht für beliebigen Text.</summary>
    public IReadOnlyList<string> HiddenFields { get; init; } = [];

    /// <summary>Aufheben, wer gedruckt hat.</summary>
    public bool RecordPersons { get; init; } = true;

    /// <summary>Wer Namen anderer sieht.</summary>
    public PersonNames PersonNames { get; init; } = PersonNames.UserManagers;

    /// <summary>Personen nach so vielen Tagen aus Verlauf und Auswertung entfernen; 0 = nie.</summary>
    public int AnonymizeAfterDays { get; init; } = 180;

    /// <summary>Auswertung nach Benutzern anbieten.</summary>
    public bool UserReport { get; init; }
}

/// <summary>Was mit altem Druckverlauf geschieht.</summary>
public enum RetentionAction
{
    /// <summary>In eine Archivdatei auslagern.</summary>
    Archive,

    /// <summary>Löschen.</summary>
    Delete,
}

/// <summary>Aufbewahrung je Art (Einstellung <c>history.retention</c>); 0 = unbegrenzt.</summary>
public sealed record HistoryRetentionSettings
{
    /// <summary>Abgeschlossene Druckaufträge.</summary>
    public int JobsDays { get; init; } = 730;

    /// <summary>Gedruckte Werte.</summary>
    public int ValuesDays { get; init; } = 365;

    /// <summary>Ereignisse und Fehler.</summary>
    public int EventsDays { get; init; } = 365;

    /// <summary>Versendete Alarme und Mails.</summary>
    public int AlertsDays { get; init; } = 180;

    /// <summary>Tageszahlen der Auswertung.</summary>
    public int NumbersDays { get; init; }

    /// <summary>Löschen oder vorher auslagern.</summary>
    public RetentionAction Action { get; init; } = RetentionAction.Archive;

    /// <summary>Ordner für Archivdateien; leer = <c>archive</c> im Datenordner.</summary>
    public string? ArchiveFolder { get; init; }

    /// <summary>Uhrzeit des täglichen Laufs (Stunde, Zeitzone des Servers).</summary>
    public int Hour { get; init; } = 2;
}

/// <summary>Modul <c>history</c>: Druckverlauf, Ereignisse, gespeicherte Ansichten, Aufbewahrung.</summary>
public sealed class HistoryModule : IModule
{
    private const int MaxDays = 36_500;

    /// <inheritdoc/>
    public string Name => "history";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton<JobRecorder>();
        services.AddSingleton<IPrintJobObserver>(sp => sp.GetRequiredService<JobRecorder>());
        services.AddSingleton<IPrintJobRecorder>(sp => sp.GetRequiredService<JobRecorder>());
        services.AddSingleton<EventLog>();
        services.AddSingleton<IEventLog>(sp => sp.GetRequiredService<EventLog>());
        services.AddSingleton<HistoryRules>();
        services.AddSingleton<JobHistory>();
        services.AddSingleton<IPrintHistory>(sp => sp.GetRequiredService<JobHistory>());
        services.AddSingleton<EventHistory>();
        services.AddSingleton<ActivityHistory>();
        services.AddSingleton<HistoryViews>();
        services.AddSingleton<ClientReports>();
        services.AddSingleton<Retention>();
        services.AddScheduledTask<RetentionTask>();
        services.AddMetricSource<HistoryMetrics>();
        services.AddEventTopic("history");

        services.AddSettings(new SettingsSection<HistoryRecordingSettings>("history.recording", Permissions.OperationsSettings)
            .Flag(s => s.RecordValues)
            .List(s => s.HiddenFields, 200, name => name.Trim('*').Length == 0 || name.Length > 200 ? "history.fieldPattern" : null)
            .Flag(s => s.RecordPersons)
            .Choice(s => s.PersonNames)
            .Integer(s => s.AnonymizeAfterDays, 0, MaxDays, "days")
            .Flag(s => s.UserReport));
        services.AddSettings(new SettingsSection<HistoryRetentionSettings>("history.retention", Permissions.OperationsArchive)
            .Integer(s => s.JobsDays, 0, MaxDays, "days")
            .Integer(s => s.ValuesDays, 0, MaxDays, "days")
            .Integer(s => s.EventsDays, 0, MaxDays, "days")
            .Integer(s => s.AlertsDays, 0, MaxDays, "days")
            .Integer(s => s.NumbersDays, 0, MaxDays, "days")
            .Choice(s => s.Action)
            .Text(s => s.ArchiveFolder, required: false, max: 400)
            .Restrict(s => s.ArchiveFolder, Permissions.OperationsSettings) // der Server schreibt dorthin den ganzen Verlauf, auch auf fremde Rechner
            .Integer(s => s.Hour, 0, 23)
            .Validate((s, v) =>
            {
                if (string.IsNullOrWhiteSpace(s.ArchiveFolder)) return;
                if (!Path.IsPathFullyQualified(s.ArchiveFolder)) v.Add("archiveFolder", "history.archive.absolutePath");
                else if (s.Action == RetentionAction.Archive && !Reports.ArchiveService.IsWritable(s.ArchiveFolder)) v.Add("archiveFolder", "history.archive.folderUnusable", ("folder", s.ArchiveFolder));
            }));
    }
}

/// <summary>
/// Druckverlauf. Werte und Mengen je Etikett liegen in Blöcken zu 100 Etiketten; Werte haben eine eigene Tabelle und lassen sich löschen,
/// ohne den Auftrag zu verlieren. <c>names</c> hält die Feldnamen, <c>data</c> nur die Werte – so findet die Suche keine Feldnamen.
/// <c>history_metadata</c> enthält die freien Angaben als „name=wert“ in Kleinschreibung zum Filtern.
/// </summary>
public sealed class M001History() : Migration("history", 1, "history", """
    CREATE TABLE history_jobs (
        id                TEXT    NOT NULL PRIMARY KEY,
        state             TEXT    NOT NULL,
        state_group       TEXT    NOT NULL,
        name              TEXT,
        printer_id        TEXT    NOT NULL,
        printer_name      TEXT    NOT NULL,
        printer_group_id  TEXT,
        template_id       TEXT,
        template_name     TEXT,
        revision          TEXT,
        labels            INTEGER NOT NULL,
        copies            INTEGER NOT NULL,
        person_kind       TEXT,
        person_id         TEXT,
        person_name       TEXT,
        on_behalf_of      TEXT,
        confirmed_by      TEXT,
        computer          TEXT,
        source            TEXT    NOT NULL,
        origin_kind       TEXT,
        origin_id         TEXT,
        origin_name       TEXT,
        created_at        BIGINT  NOT NULL,
        changed_at        BIGINT  NOT NULL,
        received_at       BIGINT  NOT NULL,
        sent_at           BIGINT,
        finished_at       BIGINT,
        error_key         TEXT,
        error             TEXT,
        reprint_of        TEXT,
        metadata          TEXT,
        material_key      TEXT,
        material_width    BIGINT,
        material_height   BIGINT,
        material_stock    TEXT,
        label_rows        INTEGER NOT NULL,
        values_state      TEXT    NOT NULL,
        errors            INTEGER NOT NULL,
        inspected_passed  INTEGER NOT NULL,
        inspected_failed  INTEGER NOT NULL,
        counted_day       INTEGER,
        external_key      TEXT,
        incomplete        INTEGER NOT NULL,
        archive_id        TEXT
    );
    CREATE INDEX ix_history_jobs_created ON history_jobs (created_at, id);
    CREATE INDEX ix_history_jobs_group ON history_jobs (state_group, created_at);
    CREATE INDEX ix_history_jobs_printer ON history_jobs (printer_id, created_at);
    CREATE INDEX ix_history_jobs_template ON history_jobs (template_id, created_at);
    CREATE INDEX ix_history_jobs_person ON history_jobs (person_id, created_at);
    CREATE INDEX ix_history_jobs_reprint ON history_jobs (reprint_of);
    CREATE INDEX ix_history_jobs_archive ON history_jobs (archive_id);
    CREATE UNIQUE INDEX ux_history_jobs_external ON history_jobs (external_key);

    CREATE TABLE history_job_steps (
        id     TEXT   NOT NULL PRIMARY KEY,
        job_id TEXT   NOT NULL REFERENCES history_jobs (id) ON DELETE CASCADE,
        at     BIGINT NOT NULL,
        state  TEXT   NOT NULL,
        error  TEXT
    );
    CREATE INDEX ix_history_job_steps_job ON history_job_steps (job_id, at);

    CREATE TABLE history_labels (
        job_id TEXT    NOT NULL REFERENCES history_jobs (id) ON DELETE CASCADE,
        block  INTEGER NOT NULL,
        data   TEXT    NOT NULL,
        PRIMARY KEY (job_id, block)
    );

    CREATE TABLE history_values (
        job_id TEXT    NOT NULL REFERENCES history_jobs (id) ON DELETE CASCADE,
        block  INTEGER NOT NULL,
        names  TEXT    NOT NULL,
        data   TEXT    NOT NULL,
        PRIMARY KEY (job_id, block)
    );

    CREATE TABLE history_metadata (
        job_id TEXT NOT NULL REFERENCES history_jobs (id) ON DELETE CASCADE,
        pair   TEXT NOT NULL,
        PRIMARY KEY (job_id, pair)
    );
    CREATE INDEX ix_history_metadata_pair ON history_metadata (pair);

    CREATE TABLE history_inspections (
        job_id TEXT    NOT NULL REFERENCES history_jobs (id) ON DELETE CASCADE,
        label  INTEGER NOT NULL,
        passed INTEGER NOT NULL,
        grade  TEXT,
        note   TEXT,
        at     BIGINT  NOT NULL,
        PRIMARY KEY (job_id, label)
    );

    CREATE TABLE history_events (
        id               TEXT    NOT NULL PRIMARY KEY,
        at               BIGINT  NOT NULL,
        received_at      BIGINT  NOT NULL,
        source           TEXT    NOT NULL,
        type             TEXT    NOT NULL,
        severity         TEXT    NOT NULL,
        error_key        TEXT,
        error            TEXT,
        args             TEXT    NOT NULL,
        message          TEXT,
        detail           TEXT,
        person_kind      TEXT,
        person_id        TEXT,
        person_name      TEXT,
        printer_id       TEXT,
        printer_name     TEXT,
        printer_group_id TEXT,
        file_id          TEXT,
        file_name        TEXT,
        job_id           TEXT,
        parent_id        TEXT,
        origin_id        TEXT,
        origin_name      TEXT,
        computer         TEXT,
        condition_key    TEXT,
        status           TEXT    NOT NULL,
        resolved_at      BIGINT,
        resolved_by      TEXT,
        resolved_comment TEXT,
        external_key     TEXT,
        archive_id       TEXT
    );
    CREATE INDEX ix_history_events_at ON history_events (at, id);
    CREATE INDEX ix_history_events_status ON history_events (status, at);
    CREATE INDEX ix_history_events_job ON history_events (job_id);
    CREATE INDEX ix_history_events_parent ON history_events (parent_id);
    CREATE INDEX ix_history_events_condition ON history_events (condition_key, status);
    CREATE INDEX ix_history_events_archive ON history_events (archive_id);
    CREATE UNIQUE INDEX ux_history_events_external ON history_events (external_key);

    CREATE TABLE history_views (
        id         TEXT    NOT NULL PRIMARY KEY,
        list       TEXT    NOT NULL,
        name       TEXT    NOT NULL,
        name_key   TEXT    NOT NULL,
        owner_id   TEXT    NOT NULL,
        shared     INTEGER NOT NULL,
        query      TEXT    NOT NULL,
        columns    TEXT    NOT NULL,
        created_at BIGINT  NOT NULL,
        created_by TEXT    NOT NULL,
        updated_at BIGINT  NOT NULL,
        updated_by TEXT    NOT NULL,
        version    INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_history_views_name_key ON history_views (list, owner_id, name_key);
    """);
