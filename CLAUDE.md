# CLAUDE.md – Setzerei

Setzerei: Label-Print-Server der ICT Baden GmbH, Gegenstück zu Plakette. Vorlagenablage mit Versionen und Freigabe, Drucker und Warteschlangen, Web-Druck, Druck-API, Automatisierung, Verlauf und Auswertung. .NET 10 / ASP.NET Core, SQLite oder PostgreSQL, Web-Oberfläche in fünf Sprachen.

**Zuerst [`ARCHITEKTUR.md`](ARCHITEKTUR.md) lesen** (Module, Datenregeln, API, Sicherheit, Druckweg). Weicht der Code davon ab, erst das Dokument ändern. Für die Oberfläche zusätzlich `src/Setzerei/wwwroot/ui/KIT.md`.

Das Repository ist öffentlich (`github.com/ict-baden/setzerei`).

## Bauen und testen

```bash
git submodule update --init
dotnet build Setzerei.slnx -c Release
dotnet test Setzerei.slnx -c Release
node --test tests/ui/*.test.mjs
npm ci --prefix tests/e2e && (cd tests/e2e && node --test "*.test.mjs")   # Browsertests, überspringen sich ohne Chrome/Edge
dotnet run --project src/Setzerei -- --demo      # http://127.0.0.1:9320, Beispieldaten, simulierte Drucker
```

„Fertig“ heißt für jede Änderung: Build ohne Fehler und **ohne neue Warnungen**, Tests grün, keine Texte fest im Code, SPDX-Kopf in jeder neuen `.cs`-, `.js`- und `.css`-Datei, öffentliche Typen und Methoden mit deutscher `<summary>`, kein `TODO` ohne Eintrag in `docs/limitations.md`.

## Regeln

- Commit-Nachrichten, Kommentare und Protokollmeldungen auf Deutsch; Bezeichner, API und Datenbank auf Englisch. `docs/` und `CHANGELOG.md` auf Englisch, Änderungen unter „Unreleased“.
- Kein Text fest im Code: jeder neue Text in alle Sprachdateien (`wwwroot/i18n/<modul>.<sprache>.json`; en, de, es, fr, zh-Hans). Unsicher: englischen Text eintragen und den Schlüssel in `_todo` aufnehmen.
- Fehler immer als `ApiException` mit Code `SET-nnnn`, eingetragen in `docs/error-codes.md`.
- Rechte prüft der Dienst in `Setzerei.Core`. Jede ändernde Aktion schreibt in derselben Transaktion in den Systemverlauf.
- SQL läuft auf SQLite und PostgreSQL unverändert. Keine Zeichenkettenverkettung mit Werten, nur Parameter. Migrationen nur anfügen.
- In Schreibtransaktionen nie rendern, senden oder auf das Netz warten.
- Kein `innerHTML` mit Daten, keine Inline-Skripte oder -Styles.
- Neue Fremdbibliotheken nur mit freizügiger Lizenz (MIT, BSD, Apache-2.0, ISC, Zlib, PostgreSQL) und Eintrag in `THIRD-PARTY-NOTICES.txt`.
- `external/plakette` wird hier nie geändert; Bedarf an Plakette wird dort als Issue gemeldet.
- **Nie echte Drucker oder Netzwerkgeräte ansprechen:** Tests und Ausprobieren nur gegen Simulatoren auf `127.0.0.1`. Eigene Datenordner in Temp, keine echten Einstellungen des Benutzers verändern.

## Clean Room

Code entsteht nur aus `ARCHITEKTUR.md`, eigenen Beschreibungen und öffentlicher Dokumentation. Kein Code, keine Texte, Symbole, Bilder oder Bezeichner aus fremden Etikettenprogrammen oder ihren Installationen; keine Marken anderer Hersteller in Produktnamen, Code oder Oberfläche. Interne Analyseunterlagen und Verweise darauf gehören nicht ins Repository, ebenso wenig Zugangsdaten oder Kundendaten.
