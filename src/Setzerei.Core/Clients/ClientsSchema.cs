// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Clients;

/// <summary>Netzlaufwerk (Zwischenablage, Sperren, fremde Eigenschaften, abgelehntes Speichern) und Beobachten.</summary>
/// <remarks>
/// <c>place</c> wie in der Ablage: Kennung des Ordners, leer für die Wurzel, oder die Kennung eines Hilfsordners aus <c>clients_scratch</c>.
/// </remarks>
public sealed class M001Clients() : Migration("clients", 1, "clients", """
    CREATE TABLE clients_scratch (
        id             TEXT    NOT NULL PRIMARY KEY,
        user_id        TEXT    NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        place          TEXT    NOT NULL,
        name           TEXT    NOT NULL,
        name_key       TEXT    NOT NULL,
        kind           TEXT    NOT NULL,
        content_sha256 TEXT,
        size           BIGINT  NOT NULL,
        file_id        TEXT,
        created_at     BIGINT  NOT NULL,
        updated_at     BIGINT  NOT NULL,
        expires_at     BIGINT  NOT NULL
    );
    CREATE UNIQUE INDEX clients_scratch_entry ON clients_scratch (user_id, place, name_key);
    CREATE INDEX clients_scratch_expires ON clients_scratch (expires_at);
    CREATE INDEX clients_scratch_content ON clients_scratch (content_sha256);

    CREATE TABLE clients_locks (
        token         TEXT    NOT NULL PRIMARY KEY,
        user_id       TEXT    NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        key_id        TEXT    NOT NULL,
        device        TEXT    NOT NULL,
        place         TEXT    NOT NULL,
        name_key      TEXT    NOT NULL,
        file_id       TEXT,
        owner         TEXT,
        seconds       INTEGER NOT NULL,
        made_checkout INTEGER NOT NULL,
        created_at    BIGINT  NOT NULL,
        expires_at    BIGINT  NOT NULL
    );
    CREATE INDEX clients_locks_file ON clients_locks (file_id);
    CREATE INDEX clients_locks_place ON clients_locks (user_id, place, name_key);
    CREATE INDEX clients_locks_expires ON clients_locks (expires_at);

    CREATE TABLE clients_properties (
        target_id TEXT NOT NULL,
        namespace TEXT NOT NULL,
        name      TEXT NOT NULL,
        value     TEXT NOT NULL,
        PRIMARY KEY (target_id, namespace, name)
    );

    CREATE TABLE clients_refusals (
        id      TEXT   NOT NULL PRIMARY KEY,
        user_id TEXT   NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        at      BIGINT NOT NULL,
        device  TEXT   NOT NULL,
        path    TEXT   NOT NULL,
        action  TEXT   NOT NULL,
        error   TEXT   NOT NULL
    );
    CREATE INDEX clients_refusals_user ON clients_refusals (user_id, at);

    CREATE TABLE clients_watches (
        user_id     TEXT    NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        kind        TEXT    NOT NULL,
        item_id     TEXT    NOT NULL,
        mail        INTEGER NOT NULL,
        seen_number BIGINT  NOT NULL,
        mail_number BIGINT  NOT NULL,
        created_at  BIGINT  NOT NULL,
        PRIMARY KEY (user_id, kind, item_id)
    );
    CREATE INDEX clients_watches_item ON clients_watches (item_id);
    """);

/// <summary>
/// Herkunft einer Hilfsdatei, die ein Programm von einer Datei der Ablage kopiert hat (<c>file_id</c>, <c>revision_id</c>; ohne Revision war es ein
/// Zwischenstand). Bekommt sie einen richtigen Namen, gilt für sie dasselbe wie für eine Kopie der Datei.
/// </summary>
public sealed class M002Origin() : Migration("clients", 2, "origin of helper files", """
    ALTER TABLE clients_scratch ADD COLUMN revision_id TEXT;
    ALTER TABLE clients_scratch ADD COLUMN draft INTEGER NOT NULL DEFAULT 0;
    """);
