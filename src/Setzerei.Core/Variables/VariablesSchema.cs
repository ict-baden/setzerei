// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Variables;

/// <summary>
/// Globale Variablen, Verlauf ihrer Werte, Datenverbindungen mit einem Ziel je Umgebung, Ersetzungen. Der Stand einer Variablen
/// (<c>value</c>, <c>repeat_state</c>, <c>last_time</c>) steht getrennt von ihren Regeln (<c>rules</c>): Weiterzählen ändert die Fassung nicht.
/// </summary>
public sealed class M001Variables() : Migration("variables", 1, "variables", """
    CREATE TABLE variables_globals (
        id               TEXT    NOT NULL PRIMARY KEY,
        name             TEXT    NOT NULL,
        name_key         TEXT    NOT NULL,
        description      TEXT,
        kind             TEXT    NOT NULL,
        rules            TEXT    NOT NULL,
        value            TEXT    NOT NULL,
        repeat_state     INTEGER NOT NULL,
        last_time        BIGINT,
        exhausted        INTEGER NOT NULL,
        value_changed_at BIGINT  NOT NULL,
        value_changed_by TEXT    NOT NULL,
        created_at       BIGINT  NOT NULL,
        created_by       TEXT    NOT NULL,
        updated_at       BIGINT  NOT NULL,
        updated_by       TEXT    NOT NULL,
        version          INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_variables_globals_name_key ON variables_globals (name_key);

    CREATE TABLE variables_values (
        id          TEXT    NOT NULL PRIMARY KEY,
        variable_id TEXT    NOT NULL REFERENCES variables_globals (id) ON DELETE CASCADE,
        changed_at  BIGINT  NOT NULL,
        changed_by  TEXT    NOT NULL,
        change      TEXT    NOT NULL,
        old_value   TEXT,
        new_value   TEXT    NOT NULL,
        amount      INTEGER
    );
    CREATE INDEX ix_variables_values_variable ON variables_values (variable_id, changed_at, id);
    CREATE INDEX ix_variables_values_time ON variables_values (changed_at, id);

    CREATE TABLE variables_connections (
        id                TEXT    NOT NULL PRIMARY KEY,
        name              TEXT    NOT NULL,
        name_key          TEXT    NOT NULL,
        description       TEXT,
        kind              TEXT    NOT NULL,
        enabled           INTEGER NOT NULL,
        allow_queries     INTEGER NOT NULL,
        allow_unencrypted INTEGER NOT NULL,
        timeout_seconds   INTEGER,
        text_file         TEXT,
        last_check_at     BIGINT,
        last_check_ok     INTEGER,
        last_check_error  TEXT,
        created_at        BIGINT  NOT NULL,
        created_by        TEXT    NOT NULL,
        updated_at        BIGINT  NOT NULL,
        updated_by        TEXT    NOT NULL,
        version           INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_variables_connections_name_key ON variables_connections (name_key);

    CREATE TABLE variables_connection_targets (
        connection_id  TEXT    NOT NULL REFERENCES variables_connections (id) ON DELETE CASCADE,
        environment    TEXT    NOT NULL,
        server         TEXT,
        port           INTEGER,
        database_name  TEXT,
        dsn            TEXT,
        file_id        TEXT,
        file_path      TEXT,
        authentication TEXT    NOT NULL,
        user_name      TEXT,
        password       TEXT,
        parameters     TEXT    NOT NULL,
        PRIMARY KEY (connection_id, environment)
    );

    CREATE TABLE variables_replacements (
        id          TEXT    NOT NULL PRIMARY KEY,
        name        TEXT    NOT NULL,
        name_key    TEXT    NOT NULL,
        description TEXT,
        purpose     TEXT    NOT NULL,
        match_mode  TEXT    NOT NULL,
        ignore_case INTEGER NOT NULL,
        enabled     INTEGER NOT NULL,
        created_at  BIGINT  NOT NULL,
        created_by  TEXT    NOT NULL,
        updated_at  BIGINT  NOT NULL,
        updated_by  TEXT    NOT NULL,
        version     INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_variables_replacements_name_key ON variables_replacements (name_key);

    CREATE TABLE variables_replacement_entries (
        id             TEXT    NOT NULL PRIMARY KEY,
        replacement_id TEXT    NOT NULL REFERENCES variables_replacements (id) ON DELETE CASCADE,
        position       INTEGER NOT NULL,
        label          TEXT,
        search_text    TEXT,
        new_text       TEXT,
        secret         TEXT
    );
    CREATE INDEX ix_variables_replacement_entries ON variables_replacement_entries (replacement_id, position);
    """);

/// <summary>Ziel nach allen Ersetzungen, für das ein Kennwort eingegeben wurde (<c>password_target</c>, Prüfsumme).</summary>
public sealed class M002PasswordTarget() : Migration("variables", 2, "password target", """
    ALTER TABLE variables_connection_targets ADD COLUMN password_target TEXT;
    """);

/// <summary>Erlaubnis, in Tabellen einer Verbindung zu schreiben.</summary>
public sealed class M003AllowWrites() : Migration("variables", 3, "allow writes", """
    ALTER TABLE variables_connections ADD COLUMN allow_writes INTEGER NOT NULL DEFAULT 0;
    """);
