// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Approval;

/// <summary>Abläufe, ihre Zuordnung zu Ordnern, Stände, geplante Wechsel und der Verlauf je Fassung.</summary>
/// <remarks>
/// <c>approval_states</c> hält nur, was gilt: die neueste Fassung und die freigegebene. Was war, steht in <c>approval_events</c> mit den Namen
/// von damals; ein Umbau des Ablaufs ändert daran nichts.
/// </remarks>
public sealed class M001Approval() : Migration("approval", 1, "approval", """
    CREATE TABLE approval_workflows (
        id          TEXT    NOT NULL PRIMARY KEY,
        name        TEXT    NOT NULL,
        name_key    TEXT    NOT NULL,
        text_key    TEXT,
        description TEXT,
        built_in    TEXT,
        created_at  BIGINT  NOT NULL,
        created_by  TEXT    NOT NULL,
        updated_at  BIGINT  NOT NULL,
        updated_by  TEXT    NOT NULL,
        version     INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX approval_workflows_name ON approval_workflows (name_key);
    CREATE UNIQUE INDEX approval_workflows_built_in ON approval_workflows (built_in);

    CREATE TABLE approval_steps (
        id              TEXT    NOT NULL PRIMARY KEY,
        workflow_id     TEXT    NOT NULL REFERENCES approval_workflows (id) ON DELETE CASCADE,
        position        INTEGER NOT NULL,
        name            TEXT    NOT NULL,
        text_key        TEXT,
        status          TEXT    NOT NULL,
        initial         INTEGER NOT NULL,
        signature       INTEGER NOT NULL,
        meaning         TEXT,
        notify          TEXT    NOT NULL,
        recipients      TEXT    NOT NULL,
        recipients_open INTEGER NOT NULL
    );
    CREATE INDEX approval_steps_workflow ON approval_steps (workflow_id, position);

    CREATE TABLE approval_transitions (
        id               TEXT    NOT NULL PRIMARY KEY,
        workflow_id      TEXT    NOT NULL REFERENCES approval_workflows (id) ON DELETE CASCADE,
        position         INTEGER NOT NULL,
        from_id          TEXT    NOT NULL,
        to_id            TEXT    NOT NULL,
        name             TEXT    NOT NULL,
        text_key         TEXT,
        role_ids         TEXT    NOT NULL,
        timed            INTEGER NOT NULL,
        other_person     TEXT    NOT NULL,
        comment_required INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX approval_transitions_ends ON approval_transitions (workflow_id, from_id, to_id);

    CREATE TABLE approval_folders (
        place       TEXT   NOT NULL PRIMARY KEY,
        folder_id   TEXT   REFERENCES library_folders (id) ON DELETE CASCADE,
        workflow_id TEXT   REFERENCES approval_workflows (id),
        updated_at  BIGINT NOT NULL,
        updated_by  TEXT   NOT NULL
    );
    CREATE INDEX approval_folders_folder ON approval_folders (folder_id);
    CREATE INDEX approval_folders_workflow ON approval_folders (workflow_id);

    CREATE TABLE approval_states (
        revision_id   TEXT   NOT NULL PRIMARY KEY,
        file_id       TEXT   NOT NULL,
        workflow_id   TEXT   NOT NULL,
        step_id       TEXT   NOT NULL,
        author_id     TEXT,
        since         BIGINT NOT NULL,
        changed_by    TEXT   NOT NULL,
        changed_by_id TEXT,
        comment       TEXT
    );
    CREATE INDEX approval_states_file ON approval_states (file_id);
    CREATE INDEX approval_states_step ON approval_states (step_id);

    CREATE TABLE approval_participants (
        revision_id  TEXT NOT NULL REFERENCES approval_states (revision_id) ON DELETE CASCADE,
        principal_id TEXT NOT NULL,
        name         TEXT NOT NULL,
        PRIMARY KEY (revision_id, principal_id)
    );

    CREATE TABLE approval_schedules (
        id            TEXT   NOT NULL PRIMARY KEY,
        file_id       TEXT   NOT NULL,
        revision_id   TEXT   NOT NULL REFERENCES approval_states (revision_id) ON DELETE CASCADE,
        transition_id TEXT   NOT NULL,
        due_at        BIGINT NOT NULL,
        comment       TEXT,
        signature     TEXT,
        recipients    TEXT,
        created_at    BIGINT NOT NULL,
        created_by    TEXT   NOT NULL
    );
    CREATE UNIQUE INDEX approval_schedules_transition ON approval_schedules (revision_id, transition_id);
    CREATE INDEX approval_schedules_due ON approval_schedules (due_at);

    CREATE TABLE approval_events (
        id             TEXT    NOT NULL PRIMARY KEY,
        file_id        TEXT    NOT NULL,
        revision_id    TEXT    NOT NULL,
        revision       TEXT    NOT NULL,
        kind           TEXT    NOT NULL,
        at             BIGINT  NOT NULL,
        actor          TEXT    NOT NULL,
        workflow       TEXT,
        workflow_text  TEXT,
        from_name      TEXT,
        from_text      TEXT,
        to_name        TEXT,
        to_text        TEXT,
        to_status      TEXT,
        action         TEXT,
        action_text    TEXT,
        comment        TEXT,
        due_at         BIGINT,
        late           INTEGER NOT NULL DEFAULT 0,
        planned_by     TEXT,
        signature      TEXT
    );
    CREATE INDEX approval_events_file ON approval_events (file_id, at);
    CREATE INDEX approval_events_revision ON approval_events (revision_id);
    """);

/// <summary>
/// Ein Stand gehört immer zu einem Schritt, den es gibt; der Verlauf nennt den Grund, aus dem etwas Vorgemerktes entfiel; und zu einer Freigabe
/// gehören die Bilder und Daten, die die Vorlage aus der Ablage holt.
/// </summary>
/// <remarks>
/// SQLite kann einen Fremdschlüssel nur mit der Tabelle anlegen, deshalb entsteht sie neu. Er gilt erst beim Bestätigen: Ein Umbau des Ablaufs
/// schreibt die Schritte neu. Indizes stehen vor den Daten, weil PostgreSQL sie bei offenen Prüfungen nicht mehr anlegt. Stände in Schritten,
/// die es nicht mehr gibt, fallen weg; <c>approval.repair</c> bringt die Dateien wieder in ihren Ablauf.
/// </remarks>
public sealed class M002ApprovedFiles() : Migration("approval", 2, "approved-files", """
    ALTER TABLE approval_events ADD COLUMN reason TEXT;

    DROP INDEX approval_states_file;
    DROP INDEX approval_states_step;
    DROP INDEX approval_schedules_transition;
    DROP INDEX approval_schedules_due;
    ALTER TABLE approval_participants RENAME TO approval_participants_old;
    ALTER TABLE approval_schedules RENAME TO approval_schedules_old;
    ALTER TABLE approval_states RENAME TO approval_states_old;

    CREATE TABLE approval_states (
        revision_id   TEXT   NOT NULL PRIMARY KEY,
        file_id       TEXT   NOT NULL,
        workflow_id   TEXT   NOT NULL,
        step_id       TEXT   NOT NULL REFERENCES approval_steps (id) DEFERRABLE INITIALLY DEFERRED,
        author_id     TEXT,
        since         BIGINT NOT NULL,
        changed_by    TEXT   NOT NULL,
        changed_by_id TEXT,
        comment       TEXT,
        files_at      BIGINT
    );
    CREATE INDEX approval_states_file ON approval_states (file_id);
    CREATE INDEX approval_states_step ON approval_states (step_id);

    CREATE TABLE approval_participants (
        revision_id  TEXT NOT NULL REFERENCES approval_states (revision_id) ON DELETE CASCADE,
        principal_id TEXT NOT NULL,
        name         TEXT NOT NULL,
        PRIMARY KEY (revision_id, principal_id)
    );

    CREATE TABLE approval_schedules (
        id            TEXT   NOT NULL PRIMARY KEY,
        file_id       TEXT   NOT NULL,
        revision_id   TEXT   NOT NULL REFERENCES approval_states (revision_id) ON DELETE CASCADE,
        transition_id TEXT   NOT NULL,
        due_at        BIGINT NOT NULL,
        comment       TEXT,
        signature     TEXT,
        recipients    TEXT,
        created_at    BIGINT NOT NULL,
        created_by    TEXT   NOT NULL
    );
    CREATE UNIQUE INDEX approval_schedules_transition ON approval_schedules (revision_id, transition_id);
    CREATE INDEX approval_schedules_due ON approval_schedules (due_at);

    CREATE TABLE approval_files (
        revision_id    TEXT    NOT NULL REFERENCES approval_states (revision_id) ON DELETE CASCADE,
        position       INTEGER NOT NULL,
        path           TEXT    NOT NULL,
        file_id        TEXT,
        name           TEXT,
        revision       TEXT,
        content_sha256 TEXT,
        size           BIGINT  NOT NULL,
        PRIMARY KEY (revision_id, position)
    );
    CREATE INDEX approval_files_content ON approval_files (content_sha256);

    INSERT INTO approval_states (revision_id, file_id, workflow_id, step_id, author_id, since, changed_by, changed_by_id, comment)
        SELECT revision_id, file_id, workflow_id, step_id, author_id, since, changed_by, changed_by_id, comment FROM approval_states_old o
        WHERE EXISTS (SELECT 1 FROM approval_steps s WHERE s.id = o.step_id);
    INSERT INTO approval_participants (revision_id, principal_id, name)
        SELECT revision_id, principal_id, name FROM approval_participants_old o WHERE EXISTS (SELECT 1 FROM approval_states s WHERE s.revision_id = o.revision_id);
    INSERT INTO approval_schedules (id, file_id, revision_id, transition_id, due_at, comment, signature, recipients, created_at, created_by)
        SELECT id, file_id, revision_id, transition_id, due_at, comment, signature, recipients, created_at, created_by FROM approval_schedules_old o
        WHERE EXISTS (SELECT 1 FROM approval_states s WHERE s.revision_id = o.revision_id);

    DROP TABLE approval_participants_old;
    DROP TABLE approval_schedules_old;
    DROP TABLE approval_states_old;
    """);
