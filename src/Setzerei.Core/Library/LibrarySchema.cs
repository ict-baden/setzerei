// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Library;

/// <summary>Ordner, Dateien, Revisionen, Sperren, Papierkorb und Suchverzeichnis.</summary>
/// <remarks>
/// <c>place</c> hält Namen je Ordner eindeutig: Kennung des Ordners, leer für die Wurzel. Im Papierkorb steht dort die eigene Kennung mit
/// Vorsatz, damit der Name am alten Ort wieder frei ist.
/// </remarks>
public sealed class M001Library() : Migration("library", 1, "library", """
    CREATE TABLE library_trash (
        id         TEXT    NOT NULL PRIMARY KEY,
        kind       TEXT    NOT NULL,
        item_id    TEXT    NOT NULL,
        name       TEXT    NOT NULL,
        name_key   TEXT    NOT NULL,
        folder_id  TEXT,
        path       TEXT    NOT NULL,
        orphaned   INTEGER NOT NULL DEFAULT 0,
        file_count INTEGER NOT NULL,
        deleted_at BIGINT  NOT NULL,
        deleted_by TEXT    NOT NULL
    );
    CREATE INDEX library_trash_deleted ON library_trash (deleted_at);
    CREATE INDEX library_trash_folder ON library_trash (folder_id);

    CREATE TABLE library_folders (
        id          TEXT    NOT NULL PRIMARY KEY,
        parent_id   TEXT    REFERENCES library_folders (id),
        place       TEXT    NOT NULL,
        name        TEXT    NOT NULL,
        name_key    TEXT    NOT NULL,
        description TEXT,
        trash_id    TEXT    REFERENCES library_trash (id),
        created_at  BIGINT  NOT NULL,
        created_by  TEXT    NOT NULL,
        updated_at  BIGINT  NOT NULL,
        updated_by  TEXT    NOT NULL,
        version     INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX library_folders_name_key ON library_folders (place, name_key);
    CREATE INDEX library_folders_parent ON library_folders (parent_id);
    CREATE INDEX library_folders_trash ON library_folders (trash_id);

    CREATE TABLE library_files (
        id           TEXT    NOT NULL PRIMARY KEY,
        folder_id    TEXT    REFERENCES library_folders (id),
        place        TEXT    NOT NULL,
        name         TEXT    NOT NULL,
        name_key     TEXT    NOT NULL,
        kind         TEXT    NOT NULL,
        description  TEXT,
        latest_id    TEXT    NOT NULL,
        published_id TEXT,
        retired      INTEGER NOT NULL DEFAULT 0,
        trash_id     TEXT    REFERENCES library_trash (id),
        created_at   BIGINT  NOT NULL,
        created_by   TEXT    NOT NULL,
        updated_at   BIGINT  NOT NULL,
        updated_by   TEXT    NOT NULL,
        version      INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX library_files_name_key ON library_files (place, name_key);
    CREATE INDEX library_files_folder ON library_files (folder_id);
    CREATE INDEX library_files_trash ON library_files (trash_id);
    CREATE INDEX library_files_latest ON library_files (latest_id);
    CREATE INDEX library_files_published ON library_files (published_id);

    CREATE TABLE library_revisions (
        id             TEXT    NOT NULL PRIMARY KEY,
        file_id        TEXT    NOT NULL REFERENCES library_files (id),
        position       INTEGER NOT NULL,
        major          INTEGER NOT NULL,
        minor          INTEGER NOT NULL,
        content_sha256 TEXT    NOT NULL,
        size           BIGINT  NOT NULL,
        template_hash  TEXT,
        issues         TEXT    NOT NULL,
        comment        TEXT,
        origin         TEXT    NOT NULL,
        source         TEXT,
        transient      INTEGER NOT NULL DEFAULT 0,
        created_at     BIGINT  NOT NULL,
        created_by     TEXT    NOT NULL,
        published_at   BIGINT,
        published_by   TEXT
    );
    CREATE UNIQUE INDEX library_revisions_position ON library_revisions (file_id, position);
    CREATE UNIQUE INDEX library_revisions_number ON library_revisions (file_id, major, minor);
    CREATE INDEX library_revisions_content ON library_revisions (content_sha256);

    CREATE TABLE library_checkouts (
        file_id        TEXT    NOT NULL PRIMARY KEY REFERENCES library_files (id),
        owner_id       TEXT    NOT NULL,
        owner          TEXT    NOT NULL,
        since          BIGINT  NOT NULL,
        content_sha256 TEXT,
        size           BIGINT,
        template_hash  TEXT,
        issues         TEXT,
        saved_at       BIGINT
    );
    CREATE INDEX library_checkouts_content ON library_checkouts (content_sha256);

    CREATE TABLE library_tags (
        target_kind TEXT NOT NULL,
        target_id   TEXT NOT NULL,
        name        TEXT NOT NULL,
        name_key    TEXT NOT NULL,
        PRIMARY KEY (target_kind, target_id, name_key)
    );
    CREATE INDEX library_tags_name ON library_tags (name_key);

    CREATE TABLE library_contents (
        content_sha256 TEXT    NOT NULL PRIMARY KEY,
        layout         INTEGER NOT NULL,
        width          DOUBLE PRECISION,
        height         DOUBLE PRECISION
    );

    CREATE TABLE library_index (
        content_sha256 TEXT    NOT NULL,
        number         INTEGER NOT NULL,
        kind           TEXT    NOT NULL,
        name           TEXT,
        value          TEXT    NOT NULL,
        search         TEXT    NOT NULL,
        PRIMARY KEY (content_sha256, number)
    );
    """);

/// <summary>Eigene Druckerbefehle je Vorlage, damit nur neue und geänderte das Recht dazu brauchen.</summary>
public sealed class M002PrinterCommands() : Migration("library", 2, "printer commands", """
    ALTER TABLE library_contents ADD COLUMN printer_commands TEXT;
    """);

/// <summary>
/// Zusammengefasste Fassungen beim Speichern aus Programmen und die Liste der Änderungen, mit der Programme und Beobachter auf dem Laufenden
/// bleiben. <c>number</c> steigt in der Reihenfolge der Transaktionen.
/// </summary>
public sealed class M003Changes() : Migration("library", 3, "changes", """
    ALTER TABLE library_revisions ADD COLUMN merged_since BIGINT;
    ALTER TABLE library_revisions ADD COLUMN saves INTEGER NOT NULL DEFAULT 1;

    CREATE TABLE library_changes (
        number    BIGINT  NOT NULL PRIMARY KEY,
        at        BIGINT  NOT NULL,
        kind      TEXT    NOT NULL,
        item_id   TEXT    NOT NULL,
        folder_id TEXT,
        name      TEXT    NOT NULL,
        change    TEXT    NOT NULL,
        draft     INTEGER NOT NULL,
        actor_id  TEXT,
        actor     TEXT
    );
    CREATE INDEX library_changes_at ON library_changes (at);
    CREATE INDEX library_changes_item ON library_changes (item_id, number);
    CREATE INDEX library_changes_folder ON library_changes (folder_id, number);
    """);

/// <summary>Ein umgezogener Ordner steht zweimal in der Liste der Änderungen; <c>departed</c> kennzeichnet den Eintrag am alten Ort.</summary>
public sealed class M004Departed() : Migration("library", 4, "departed folders", """
    ALTER TABLE library_changes ADD COLUMN departed INTEGER NOT NULL DEFAULT 0;
    """);
