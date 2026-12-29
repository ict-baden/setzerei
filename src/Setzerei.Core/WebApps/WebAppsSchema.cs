// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.WebApps;

/// <summary>Anwendungen, Berechtigte, Arbeitsplätze, Kurzcodes und Einmal-Links.</summary>
public sealed class M001WebApps() : Migration("webapps", 1, "web-apps", """
    CREATE TABLE webapps_apps (
        id               TEXT    NOT NULL PRIMARY KEY,
        name             TEXT    NOT NULL,
        name_key         TEXT    NOT NULL,
        description      TEXT,
        enabled          INTEGER NOT NULL,
        draft            TEXT    NOT NULL,
        published        TEXT,
        asset_folders    TEXT    NOT NULL,
        published_number INTEGER NOT NULL,
        published_at     BIGINT,
        published_by     TEXT,
        created_at       BIGINT  NOT NULL,
        created_by       TEXT    NOT NULL,
        updated_at       BIGINT  NOT NULL,
        updated_by       TEXT    NOT NULL,
        version          INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_webapps_apps_name_key ON webapps_apps (name_key);

    CREATE TABLE webapps_members (
        app_id       TEXT    NOT NULL REFERENCES webapps_apps (id) ON DELETE CASCADE,
        kind         TEXT    NOT NULL,
        member_id    TEXT    NOT NULL,
        position     INTEGER NOT NULL,
        printer_ids  TEXT    NOT NULL,
        field_values TEXT    NOT NULL,
        PRIMARY KEY (app_id, kind, member_id)
    );
    CREATE INDEX ix_webapps_members_member ON webapps_members (kind, member_id);

    CREATE TABLE webapps_stations (
        id                   TEXT    NOT NULL PRIMARY KEY,
        name                 TEXT    NOT NULL,
        name_key             TEXT    NOT NULL,
        description          TEXT,
        enabled              INTEGER NOT NULL,
        printer_ids          TEXT    NOT NULL,
        app_ids              TEXT,
        code_sign_in         INTEGER NOT NULL,
        password_sign_in     INTEGER NOT NULL,
        idle_seconds         INTEGER NOT NULL,
        sign_out_after_print INTEGER NOT NULL,
        key_hash             TEXT,
        pairing_hash         TEXT,
        pairing_expires_at   BIGINT,
        paired_at            BIGINT,
        paired_client        TEXT,
        last_seen_at         BIGINT,
        last_address         TEXT,
        created_at           BIGINT  NOT NULL,
        created_by           TEXT    NOT NULL,
        updated_at           BIGINT  NOT NULL,
        updated_by           TEXT    NOT NULL,
        version              INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_webapps_stations_name_key ON webapps_stations (name_key);
    CREATE UNIQUE INDEX ux_webapps_stations_key ON webapps_stations (key_hash);
    CREATE UNIQUE INDEX ux_webapps_stations_pairing ON webapps_stations (pairing_hash);

    CREATE TABLE webapps_codes (
        id           TEXT   NOT NULL PRIMARY KEY,
        user_id      TEXT   NOT NULL,
        kind         TEXT   NOT NULL,
        code_hash    TEXT   NOT NULL,
        label        TEXT,
        created_at   BIGINT NOT NULL,
        created_by   TEXT   NOT NULL,
        last_used_at BIGINT
    );
    CREATE UNIQUE INDEX ux_webapps_codes_hash ON webapps_codes (code_hash);
    CREATE INDEX ix_webapps_codes_user ON webapps_codes (user_id);

    CREATE TABLE webapps_links (
        id         TEXT   NOT NULL PRIMARY KEY,
        key_hash   TEXT   NOT NULL,
        user_id    TEXT   NOT NULL,
        app_id     TEXT   NOT NULL REFERENCES webapps_apps (id) ON DELETE CASCADE,
        created_by TEXT   NOT NULL,
        expires_at BIGINT NOT NULL
    );
    CREATE UNIQUE INDEX ux_webapps_links_key ON webapps_links (key_hash);
    CREATE INDEX ix_webapps_links_expires ON webapps_links (expires_at);
    """);

/// <summary>
/// Fehlversuche je Arbeitsplatz (vorher nur im Speicher eines Knotens), Weg zur Verwaltung je Arbeitsplatz abschaltbar, Kurzcodes und Ausweise
/// getrennt. Ohne Anmeldung mit Kennwort war der Weg zur Verwaltung nie gewollt.
/// </summary>
public sealed class M002StationSafety() : Migration("webapps", 2, "station-safety", """
    CREATE TABLE webapps_station_failures (
        id         TEXT   NOT NULL PRIMARY KEY,
        station_id TEXT   NOT NULL REFERENCES webapps_stations (id) ON DELETE CASCADE,
        failed_at  BIGINT NOT NULL
    );
    CREATE INDEX ix_webapps_station_failures_station ON webapps_station_failures (station_id, failed_at);

    ALTER TABLE webapps_stations ADD COLUMN management_sign_in INTEGER NOT NULL DEFAULT 1;
    UPDATE webapps_stations SET management_sign_in = password_sign_in;

    ALTER TABLE webapps_codes ADD COLUMN digits INTEGER;
    UPDATE webapps_codes SET digits = 6 WHERE kind = 'code';
    DROP INDEX ux_webapps_codes_hash;
    CREATE UNIQUE INDEX ux_webapps_codes_hash ON webapps_codes (kind, code_hash);
    """);
