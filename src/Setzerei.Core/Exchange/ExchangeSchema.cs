// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Exchange;

/// <summary>Abgleich zwischen Servern und Übernahme von Beständen.</summary>
/// <remarks>
/// <c>exchange_partners</c> beschreibt, wer hier holen darf; <c>exchange_sources</c>, von wo dieser Server holt. <c>exchange_items</c> merkt sich
/// zu jedem Gegenstand der Quelle, was hier daraus wurde: Daran erkennt der nächste Lauf örtliche Änderungen, Umbenennungen und Gelöschtes.
/// </remarks>
public sealed class M001Exchange() : Migration("exchange", 1, "exchange", """
    CREATE TABLE exchange_instance (
        id         TEXT   NOT NULL PRIMARY KEY,
        created_at BIGINT NOT NULL
    );

    CREATE TABLE exchange_partners (
        id                TEXT    NOT NULL PRIMARY KEY,
        name              TEXT    NOT NULL,
        name_key          TEXT    NOT NULL,
        enabled           INTEGER NOT NULL,
        key_hash          TEXT    NOT NULL,
        key_prefix        TEXT    NOT NULL,
        key_created_at    BIGINT  NOT NULL,
        folders           TEXT,
        parts             TEXT    NOT NULL,
        networks          TEXT    NOT NULL,
        expires_at        BIGINT,
        last_used_at      BIGINT,
        last_used_address TEXT,
        last_used_name    TEXT,
        created_at        BIGINT  NOT NULL,
        created_by        TEXT    NOT NULL,
        updated_at        BIGINT  NOT NULL,
        updated_by        TEXT    NOT NULL,
        version           INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX exchange_partners_name_key ON exchange_partners (name_key);
    CREATE UNIQUE INDEX exchange_partners_key_hash ON exchange_partners (key_hash);

    CREATE TABLE exchange_sources (
        id            TEXT    NOT NULL PRIMARY KEY,
        name          TEXT    NOT NULL,
        name_key      TEXT    NOT NULL,
        url           TEXT    NOT NULL,
        secret        TEXT    NOT NULL,
        certificate   TEXT,
        enabled       INTEGER NOT NULL,
        definition    TEXT    NOT NULL,
        protect       INTEGER NOT NULL,
        remote_id     TEXT,
        remote        TEXT,
        next_run_at   BIGINT,
        last_check_at BIGINT,
        last_error    TEXT,
        created_at    BIGINT  NOT NULL,
        created_by    TEXT    NOT NULL,
        updated_at    BIGINT  NOT NULL,
        updated_by    TEXT    NOT NULL,
        version       INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX exchange_sources_name_key ON exchange_sources (name_key);

    CREATE TABLE exchange_items (
        source_id         TEXT    NOT NULL REFERENCES exchange_sources (id) ON DELETE CASCADE,
        kind              TEXT    NOT NULL,
        remote_id         TEXT    NOT NULL,
        remote_name       TEXT    NOT NULL,
        remote_parent     TEXT,
        remote_revision   TEXT,
        remote_number     TEXT,
        remote_hash       TEXT,
        remote_retired    INTEGER NOT NULL DEFAULT 0,
        local_id          TEXT,
        local_revision_id TEXT,
        local_hash        TEXT,
        ignored           TEXT,
        passage           INTEGER NOT NULL DEFAULT 0,
        gone_at           BIGINT,
        synced_at         BIGINT  NOT NULL,
        PRIMARY KEY (source_id, kind, remote_id)
    );
    CREATE INDEX exchange_items_local ON exchange_items (kind, local_id);

    CREATE TABLE exchange_maps (
        source_id   TEXT NOT NULL REFERENCES exchange_sources (id) ON DELETE CASCADE,
        kind        TEXT NOT NULL,
        remote_id   TEXT NOT NULL,
        remote_name TEXT NOT NULL,
        local_id    TEXT,
        PRIMARY KEY (source_id, kind, remote_id)
    );

    CREATE TABLE exchange_runs (
        id           TEXT    NOT NULL PRIMARY KEY,
        source_id    TEXT    NOT NULL REFERENCES exchange_sources (id) ON DELETE CASCADE,
        source_name  TEXT    NOT NULL,
        occasion     TEXT    NOT NULL,
        state        TEXT    NOT NULL,
        is_open      INTEGER NOT NULL,
        cancel       INTEGER NOT NULL DEFAULT 0,
        started_by   TEXT    NOT NULL,
        created_at   BIGINT  NOT NULL,
        planned_at   BIGINT,
        started_at   BIGINT,
        finished_at  BIGINT,
        total        INTEGER NOT NULL DEFAULT 0,
        done         INTEGER NOT NULL DEFAULT 0,
        failed       INTEGER NOT NULL DEFAULT 0,
        waiting      INTEGER NOT NULL DEFAULT 0,
        gone         INTEGER NOT NULL DEFAULT 0,
        unchanged    INTEGER NOT NULL DEFAULT 0,
        bytes        BIGINT  NOT NULL DEFAULT 0,
        error        TEXT
    );
    CREATE INDEX exchange_runs_source ON exchange_runs (source_id, created_at);
    CREATE INDEX exchange_runs_open ON exchange_runs (is_open);

    CREATE TABLE exchange_run_items (
        id            TEXT    NOT NULL PRIMARY KEY,
        run_id        TEXT    NOT NULL REFERENCES exchange_runs (id) ON DELETE CASCADE,
        position      INTEGER NOT NULL,
        kind          TEXT    NOT NULL,
        remote_id     TEXT    NOT NULL,
        name          TEXT    NOT NULL,
        path          TEXT    NOT NULL,
        action        TEXT    NOT NULL,
        conflict      TEXT,
        decision      TEXT,
        state         TEXT    NOT NULL,
        remote_number TEXT,
        local_number  TEXT,
        local_id      TEXT,
        size          BIGINT  NOT NULL DEFAULT 0,
        data          TEXT    NOT NULL,
        error         TEXT,
        finished_at   BIGINT
    );
    CREATE INDEX exchange_run_items_run ON exchange_run_items (run_id, position);

    CREATE TABLE exchange_origins (
        revision_id  TEXT   NOT NULL PRIMARY KEY,
        kind         TEXT   NOT NULL,
        source_id    TEXT,
        source_name  TEXT   NOT NULL,
        instance     TEXT,
        number       TEXT,
        author       TEXT,
        authored_at  BIGINT,
        publisher    TEXT,
        published_at BIGINT,
        approvals    TEXT   NOT NULL,
        fetched_at   BIGINT NOT NULL,
        run_id       TEXT
    );

    CREATE TABLE exchange_imports (
        id          TEXT    NOT NULL PRIMARY KEY,
        name        TEXT    NOT NULL,
        way         TEXT    NOT NULL,
        state       TEXT    NOT NULL,
        is_open     INTEGER NOT NULL,
        cancel      INTEGER NOT NULL DEFAULT 0,
        owner_id    TEXT,
        folder_path TEXT,
        options     TEXT    NOT NULL,
        summary     TEXT,
        total       INTEGER NOT NULL DEFAULT 0,
        done        INTEGER NOT NULL DEFAULT 0,
        failed      INTEGER NOT NULL DEFAULT 0,
        skipped     INTEGER NOT NULL DEFAULT 0,
        bytes       BIGINT  NOT NULL DEFAULT 0,
        error       TEXT,
        created_at  BIGINT  NOT NULL,
        created_by  TEXT    NOT NULL,
        touched_at  BIGINT  NOT NULL,
        started_at  BIGINT,
        finished_at BIGINT,
        version     INTEGER NOT NULL
    );
    CREATE INDEX exchange_imports_open ON exchange_imports (is_open);

    CREATE TABLE exchange_import_items (
        id             TEXT    NOT NULL PRIMARY KEY,
        import_id      TEXT    NOT NULL REFERENCES exchange_imports (id) ON DELETE CASCADE,
        position       INTEGER NOT NULL,
        kind           TEXT    NOT NULL,
        path           TEXT    NOT NULL,
        path_key       TEXT    NOT NULL,
        name           TEXT    NOT NULL,
        size           BIGINT  NOT NULL,
        content_sha256 TEXT,
        state          TEXT    NOT NULL,
        severity       TEXT    NOT NULL,
        issues         TEXT    NOT NULL,
        data           TEXT    NOT NULL,
        result         TEXT,
        local_id       TEXT,
        error          TEXT
    );
    CREATE UNIQUE INDEX exchange_import_items_path ON exchange_import_items (import_id, kind, path_key);
    CREATE INDEX exchange_import_items_order ON exchange_import_items (import_id, position);
    """);

/// <summary>Angaben für den genauen Vergleich: Zeit und Weg einer Fassung, zurückgenommene Freigaben, ausgelassene Dateien, eine einzige Kennung.</summary>
public sealed class M002Provenance() : Migration("exchange", 2, "provenance", """
    ALTER TABLE exchange_items ADD COLUMN remote_at BIGINT;
    ALTER TABLE exchange_items ADD COLUMN withdrawn_at BIGINT;
    ALTER TABLE exchange_origins ADD COLUMN via TEXT;
    ALTER TABLE exchange_origins ADD COLUMN imported_by TEXT;
    ALTER TABLE exchange_imports ADD COLUMN ignored INTEGER NOT NULL DEFAULT 0;
    ALTER TABLE exchange_imports ADD COLUMN ignored_paths TEXT;

    DELETE FROM exchange_instance WHERE id <> (SELECT id FROM exchange_instance ORDER BY created_at, id LIMIT 1);
    ALTER TABLE exchange_instance ADD COLUMN slot INTEGER NOT NULL DEFAULT 1 CHECK (slot = 1);
    CREATE UNIQUE INDEX exchange_instance_slot ON exchange_instance (slot);
    """);
