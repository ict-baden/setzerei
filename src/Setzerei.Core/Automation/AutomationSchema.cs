// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Automation;

/// <summary>Automatiken, ihre aktivierten Fassungen und Ausführungen.</summary>
public sealed class M001Automations() : Migration("automation", 1, "automations", """
    CREATE TABLE automation_automations (
        id              TEXT    NOT NULL PRIMARY KEY,
        name            TEXT    NOT NULL,
        name_key        TEXT    NOT NULL,
        description     TEXT,
        source_kind     TEXT    NOT NULL,
        enabled         INTEGER NOT NULL,
        trial           INTEGER NOT NULL,
        draft           TEXT    NOT NULL,
        draft_changed   INTEGER NOT NULL,
        draft_password  TEXT,
        active          TEXT,
        active_password TEXT,
        active_number   INTEGER NOT NULL,
        activated_at    BIGINT,
        activated_by    TEXT,
        key_hash        TEXT,
        key_start       TEXT,
        key_created_at  BIGINT,
        sample_sha256   TEXT,
        sample_name     TEXT,
        bookmark        TEXT,
        problem         TEXT,
        problem_at      BIGINT,
        problem_told    INTEGER NOT NULL,
        error_count     INTEGER NOT NULL,
        run_count       BIGINT  NOT NULL,
        last_run_at     BIGINT,
        created_at      BIGINT  NOT NULL,
        created_by      TEXT    NOT NULL,
        updated_at      BIGINT  NOT NULL,
        updated_by      TEXT    NOT NULL,
        version         INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_automation_automations_name_key ON automation_automations (name_key);
    CREATE UNIQUE INDEX ux_automation_automations_key_hash ON automation_automations (key_hash) WHERE key_hash IS NOT NULL;

    CREATE TABLE automation_versions (
        automation_id TEXT    NOT NULL REFERENCES automation_automations (id) ON DELETE CASCADE,
        number        INTEGER NOT NULL,
        definition    TEXT    NOT NULL,
        created_at    BIGINT  NOT NULL,
        created_by    TEXT    NOT NULL,
        PRIMARY KEY (automation_id, number)
    );

    CREATE TABLE automation_runs (
        id              TEXT    NOT NULL PRIMARY KEY,
        automation_id   TEXT    NOT NULL REFERENCES automation_automations (id) ON DELETE CASCADE,
        number          BIGINT  NOT NULL,
        state           TEXT    NOT NULL,
        is_open         INTEGER NOT NULL,
        trial           INTEGER NOT NULL,
        delivery_key    TEXT    NOT NULL,
        source_ref      TEXT,
        acknowledged    INTEGER NOT NULL,
        content_key     TEXT,
        original_id     TEXT,
        repeat_of       TEXT,
        requested_by    TEXT,
        input_sha256    TEXT,
        input_size      BIGINT  NOT NULL,
        input_name      TEXT,
        sender          TEXT,
        subject         TEXT,
        extra           TEXT,
        definition      INTEGER,
        run_as          TEXT,
        plan_sha256     TEXT,
        received_at     BIGINT  NOT NULL,
        started_at      BIGINT,
        finished_at     BIGINT,
        attempts        INTEGER NOT NULL,
        next_attempt_at BIGINT  NOT NULL,
        records         INTEGER NOT NULL,
        skipped         INTEGER NOT NULL,
        jobs            INTEGER NOT NULL,
        accepted        INTEGER NOT NULL,
        labels          BIGINT  NOT NULL,
        printed         BIGINT  NOT NULL,
        error           TEXT
    );
    CREATE UNIQUE INDEX ux_automation_runs_delivery ON automation_runs (automation_id, delivery_key) WHERE acknowledged = 0;
    CREATE INDEX ix_automation_runs_number ON automation_runs (automation_id, number);
    CREATE INDEX ix_automation_runs_open ON automation_runs (automation_id, number) WHERE is_open = 1;
    CREATE INDEX ix_automation_runs_content ON automation_runs (automation_id, content_key, received_at) WHERE content_key IS NOT NULL;
    CREATE INDEX ix_automation_runs_source ON automation_runs (automation_id, source_ref) WHERE source_ref IS NOT NULL;
    CREATE INDEX ix_automation_runs_received ON automation_runs (received_at, id);

    CREATE TABLE automation_run_jobs (
        run_id        TEXT    NOT NULL REFERENCES automation_runs (id) ON DELETE CASCADE,
        number        INTEGER NOT NULL,
        step          INTEGER NOT NULL,
        first_record  INTEGER NOT NULL,
        state         TEXT    NOT NULL,
        template_id   TEXT    NOT NULL,
        template_name TEXT    NOT NULL,
        printer_id    TEXT,
        printer_name  TEXT,
        labels        INTEGER NOT NULL,
        submitted_at  BIGINT,
        job_id        TEXT,
        error         TEXT,
        PRIMARY KEY (run_id, number)
    );
    CREATE INDEX ix_automation_run_jobs_job ON automation_run_jobs (job_id) WHERE job_id IS NOT NULL;

    CREATE TABLE automation_replies (
        run_id          TEXT    NOT NULL REFERENCES automation_runs (id) ON DELETE CASCADE,
        kind            TEXT    NOT NULL,
        state           TEXT    NOT NULL,
        attempts        INTEGER NOT NULL,
        next_attempt_at BIGINT  NOT NULL,
        finished_at     BIGINT,
        error           TEXT,
        PRIMARY KEY (run_id, kind)
    );
    CREATE INDEX ix_automation_replies_pending ON automation_replies (run_id) WHERE state = 'pending';
    """);

/// <summary>Zähler für Eingaben, die den Server mitreißen, Vermerk eines laufenden Löschens, und der Schlüssel des HTTP-Eingangs mit Übergang und letzter Benutzung.</summary>
public sealed class M002CrashesAndKeys() : Migration("automation", 2, "crashes-and-keys", """
    ALTER TABLE automation_runs ADD COLUMN begun INTEGER NOT NULL DEFAULT 0;
    ALTER TABLE automation_automations ADD COLUMN deleting_since BIGINT;
    ALTER TABLE automation_automations ADD COLUMN key_used_at BIGINT;
    ALTER TABLE automation_automations ADD COLUMN old_key_hash TEXT;
    ALTER TABLE automation_automations ADD COLUMN old_key_start TEXT;
    ALTER TABLE automation_automations ADD COLUMN old_key_until BIGINT;
    ALTER TABLE automation_automations ADD COLUMN old_key_used_at BIGINT;
    """);
