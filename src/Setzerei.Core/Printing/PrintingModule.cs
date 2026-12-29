// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>Aufbewahrung (Einstellung <c>printing.retention</c>).</summary>
public sealed record PrintRetentionSettings
{
    /// <summary>Tage, die fertige Druckdaten bleiben; so lange ist ein byteidentischer Nachdruck möglich.</summary>
    public int DataDays { get; init; } = 30;

    /// <summary>Tage, die eingegebene Werte bleiben; so lange ist ein neu erzeugter Nachdruck möglich.</summary>
    public int ValueDays { get; init; } = 90;

    /// <summary>Tage, die Aufträge bleiben.</summary>
    public int JobDays { get; init; } = 365;
}

/// <summary>Nachdruck (Einstellung <c>printing.reprint</c>).</summary>
public sealed record ReprintSettings
{
    /// <summary>Ein Grund ist Pflicht.</summary>
    public bool ReasonRequired { get; init; }
}

/// <summary>Senden (Einstellung <c>printing.sending</c>).</summary>
public sealed record SendingSettings
{
    /// <summary>Nach dem Senden beim Drucker nachfragen, ob alles gedruckt ist (nur ZPL über Netzwerk).</summary>
    public bool Confirm { get; init; } = true;

    /// <summary>So lange wird höchstens nachgefragt.</summary>
    public int ConfirmMinutes { get; init; } = 15;
}

/// <summary>Modul <c>printing</c>: Druckdaten, Aufträge, Warteschlangen, Senden.</summary>
public sealed class PrintingModule : IModule
{
    /// <inheritdoc/>
    public string Name => "printing";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.TryAddSingleton(new PrintingOptions { AllowFiles = options.Demo });
        services.TryAddSingleton(new QueueTimes());
        services.AddSingleton<WriteBatcher>();
        services.AddSingleton<PrintJobStore>();
        services.AddSingleton<IRevisionUse, PrintedRevisions>();
        services.AddSingleton<PrintDataBuilder>();
        services.AddSingleton<PrinterChooser>();
        services.AddSingleton<PrintJobService>();
        services.AddSingleton<IPrintService>(sp => sp.GetRequiredService<PrintJobService>());
        services.AddSingleton<PrintFormService>();
        services.AddSingleton<PrintQueueService>();
        services.AddSingleton<IPrintTransport, NetworkPrintTransport>();
        services.AddSingleton<IPrintTransport, TlsPrintTransport>();
        services.AddSingleton<IPrintTransport, LprPrintTransport>();
        services.AddSingleton<IPrintTransport, SystemPrintTransport>();
        services.AddSingleton<IPrintTransport, FilePrintTransport>();
        services.AddSingleton<PrintSender>();
        services.AddSingleton<QueueManager>();
        services.AddHostedService(sp => sp.GetRequiredService<QueueManager>());

        services.AddStartupStep<ReleaseOldLeases>();
        services.AddRestoreCleanup<PrintingRestoreCleanup>();
        services.AddScheduledTask<PrintingCleanupTask>();
        services.AddNoticeSource<PrintingNotices>();
        services.AddSingleton<PrintJobCounter>();
        services.AddSingleton<IPrintJobObserver>(sp => sp.GetRequiredService<PrintJobCounter>());
        services.AddMetricSource<PrintingMetrics>();
        services.AddEventTopic("jobs");
        services.AddContentReference("print_jobs", "data_sha256");

        services.AddSettings(new SettingsSection<PrintRetentionSettings>("printing.retention", Permissions.OperationsArchive)
            .Integer(s => s.DataDays, 1, 3650, "days")
            .Integer(s => s.ValueDays, 1, 3650, "days")
            .Integer(s => s.JobDays, 1, 3650, "days")
            .Validate((s, v) =>
            {
                if (s.DataDays > s.JobDays) v.Add("dataDays", "printing.longerThanJobs");
                if (s.ValueDays > s.JobDays) v.Add("valueDays", "printing.longerThanJobs");
            }));
        services.AddSettings(new SettingsSection<ReprintSettings>("printing.reprint", Permissions.OperationsSettings).Flag(s => s.ReasonRequired));
        services.AddSettings(new SettingsSection<SendingSettings>("printing.sending", Permissions.OperationsSettings)
            .Flag(s => s.Confirm)
            .Integer(s => s.ConfirmMinutes, 1, 240, "minutes"));
    }
}

/// <summary>Schalter des Programms, nicht des Verwalters.</summary>
internal sealed record PrintingOptions
{
    /// <summary>Drucker der Art <see cref="Printers.PrinterConnection.File"/> schreiben (Demo, Tests).</summary>
    public bool AllowFiles { get; init; }
}

/// <summary>Druckaufträge, Eingaben, Verlauf je Auftrag, Wiederholschlüssel, gemerkte Werte.</summary>
public sealed class M001PrintJobs() : Migration("printing", 1, "jobs", """
    CREATE TABLE print_jobs (
        id                     TEXT    NOT NULL PRIMARY KEY,
        state                  TEXT    NOT NULL,
        is_open                INTEGER NOT NULL,
        name                   TEXT,
        printer_id             TEXT    NOT NULL,
        printer_name           TEXT    NOT NULL,
        printer_group_id       TEXT,
        requested_printer_id   TEXT    NOT NULL,
        requested_printer_name TEXT    NOT NULL,
        member_ids             TEXT,
        tried_ids              TEXT,
        redirected             INTEGER NOT NULL,
        file_id                TEXT,
        file_name              TEXT,
        revision_id            TEXT,
        revision               TEXT,
        published              INTEGER NOT NULL,
        template_hash          TEXT,
        language               TEXT    NOT NULL,
        label_language         TEXT,
        dpi                    INTEGER NOT NULL,
        quantity               INTEGER NOT NULL,
        copies                 INTEGER NOT NULL,
        labels                 INTEGER NOT NULL,
        data_sha256            TEXT,
        data_size              BIGINT  NOT NULL,
        warnings               TEXT,
        source                 TEXT    NOT NULL,
        origin_kind            TEXT,
        origin_id              TEXT,
        origin_name            TEXT,
        created_at             BIGINT  NOT NULL,
        created_by             TEXT    NOT NULL,
        created_by_id          TEXT,
        on_behalf_of           TEXT,
        computer               TEXT,
        changed_at             BIGINT  NOT NULL,
        priority               INTEGER NOT NULL,
        queue_order            BIGINT  NOT NULL,
        hold_until             BIGINT,
        next_attempt_at        BIGINT  NOT NULL,
        attempts               INTEGER NOT NULL,
        error                  TEXT,
        confirmed_by           TEXT,
        confirm_at             BIGINT,
        fence                  BIGINT,
        node                   TEXT,
        sent_at                BIGINT,
        reprint_of             TEXT,
        reason                 TEXT,
        version                INTEGER NOT NULL
    );
    CREATE INDEX ix_print_jobs_queue ON print_jobs (printer_id, queue_order, id) WHERE is_open = 1;
    CREATE INDEX ix_print_jobs_confirm ON print_jobs (confirm_at) WHERE confirm_at IS NOT NULL;
    CREATE INDEX ix_print_jobs_created ON print_jobs (created_at, id);
    CREATE INDEX ix_print_jobs_creator ON print_jobs (created_by_id, created_at);
    CREATE INDEX ix_print_jobs_printer ON print_jobs (printer_id, created_at);
    CREATE INDEX ix_print_jobs_file ON print_jobs (file_id, created_at);
    CREATE INDEX ix_print_jobs_reprint ON print_jobs (reprint_of) WHERE reprint_of IS NOT NULL;
    CREATE INDEX ix_print_jobs_data ON print_jobs (data_sha256);
    CREATE INDEX ix_print_jobs_unclear ON print_jobs (changed_at) WHERE state = 'unclear';

    CREATE TABLE print_job_inputs (
        job_id     TEXT   NOT NULL PRIMARY KEY REFERENCES print_jobs (id) ON DELETE CASCADE,
        input      TEXT   NOT NULL,
        created_at BIGINT NOT NULL
    );
    CREATE INDEX ix_print_job_inputs_created ON print_job_inputs (created_at);

    CREATE TABLE print_job_events (
        id      TEXT   NOT NULL PRIMARY KEY,
        job_id  TEXT   NOT NULL REFERENCES print_jobs (id) ON DELETE CASCADE,
        at      BIGINT NOT NULL,
        action  TEXT   NOT NULL,
        state   TEXT   NOT NULL,
        actor   TEXT,
        error   TEXT,
        comment TEXT,
        details TEXT
    );
    CREATE INDEX ix_print_job_events_job ON print_job_events (job_id, id);

    CREATE TABLE print_job_keys (
        actor_key    TEXT   NOT NULL,
        idem_key     TEXT   NOT NULL,
        job_id       TEXT   NOT NULL REFERENCES print_jobs (id) ON DELETE CASCADE,
        request_hash TEXT   NOT NULL,
        created_at   BIGINT NOT NULL,
        PRIMARY KEY (actor_key, idem_key)
    );
    CREATE INDEX ix_print_job_keys_created ON print_job_keys (created_at);
    CREATE INDEX ix_print_job_keys_job ON print_job_keys (job_id);

    CREATE TABLE print_remembered (
        file_id    TEXT   NOT NULL PRIMARY KEY,
        items      TEXT   NOT NULL,
        updated_at BIGINT NOT NULL
    );
    """);

/// <summary>Weg und Adresse, an die ein Auftrag tatsächlich ging: Nur dieses Gerät kann ihn bestätigen.</summary>
public sealed class M002SentTo() : Migration("printing", 2, "sent to", """
    ALTER TABLE print_jobs ADD COLUMN sent_to TEXT;
    """);
