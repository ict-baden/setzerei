// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Security;

/// <summary>Anmeldeanbieter und angemeldete Programme.</summary>
public sealed class M003Providers() : Migration("security", 3, "providers", """
    CREATE TABLE security_providers (
        id              TEXT    NOT NULL PRIMARY KEY,
        name            TEXT    NOT NULL,
        name_key        TEXT    NOT NULL,
        kind            TEXT    NOT NULL,
        enabled         INTEGER NOT NULL,
        position        INTEGER NOT NULL,
        create_users    INTEGER NOT NULL,
        role_ids        TEXT    NOT NULL,
        settings        TEXT    NOT NULL,
        secret          TEXT,
        last_sync_at    BIGINT,
        last_sync_ok    INTEGER,
        last_sync       TEXT,
        created_at      BIGINT  NOT NULL,
        created_by      TEXT    NOT NULL,
        updated_at      BIGINT  NOT NULL,
        updated_by      TEXT    NOT NULL,
        version         INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_providers_name_key ON security_providers (name_key);

    ALTER TABLE security_sessions ADD COLUMN sign_out_hint TEXT;

    CREATE TABLE security_program_requests (
        id              TEXT    NOT NULL PRIMARY KEY,
        user_code       TEXT    NOT NULL,
        program         TEXT    NOT NULL,
        program_version TEXT,
        device          TEXT    NOT NULL,
        address         TEXT,
        status          TEXT    NOT NULL,
        user_id         TEXT    REFERENCES security_users (id) ON DELETE CASCADE,
        created_at      BIGINT  NOT NULL,
        expires_at      BIGINT  NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_program_requests_code ON security_program_requests (user_code);
    CREATE INDEX ix_security_program_requests_expires ON security_program_requests (expires_at);

    CREATE TABLE security_programs (
        id                TEXT    NOT NULL PRIMARY KEY,
        user_id           TEXT    NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        program           TEXT    NOT NULL,
        program_version   TEXT,
        device            TEXT    NOT NULL,
        access_hash       TEXT    NOT NULL,
        access_expires_at BIGINT  NOT NULL,
        refresh_hash      TEXT    NOT NULL,
        previous_hash     TEXT,
        confirmed         INTEGER NOT NULL,
        rotated_at        BIGINT  NOT NULL,
        address           TEXT,
        created_at        BIGINT  NOT NULL,
        last_used_at      BIGINT  NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_programs_access ON security_programs (access_hash);
    CREATE UNIQUE INDEX ux_security_programs_refresh ON security_programs (refresh_hash);
    CREATE UNIQUE INDEX ux_security_programs_previous ON security_programs (previous_hash);
    CREATE INDEX ix_security_programs_user ON security_programs (user_id);
    CREATE INDEX ix_security_programs_used ON security_programs (last_used_at);
    """);

/// <summary>Bestätigungen einer beim Anbieter wiederholten Anmeldung; jede gilt einmal und nur kurz. Gespeichert ist nur ihre Prüfsumme.</summary>
public sealed class M004Confirmations() : Migration("security", 4, "confirmations", """
    CREATE TABLE security_confirmations (
        id         TEXT   NOT NULL PRIMARY KEY,
        user_id    TEXT   NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        expires_at BIGINT NOT NULL
    );
    CREATE INDEX security_confirmations_user ON security_confirmations (user_id);
    """);
