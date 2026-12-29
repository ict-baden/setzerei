# Architektur – Setzerei

Setzerei ist der Server zu [Plakette](https://github.com/ict-baden/plakette): zentrale Vorlagenablage mit Versionen und Freigabe, Druckerverzeichnis mit Warteschlangen, Web-Druck, Druck-API, Automatisierung, Verlauf und Auswertung. Plakette entwirft, die Setzerei druckt.

Dieses Dokument ist der Vertrag für alle Module. Weicht der Code ab, wird erst dieses Dokument geändert.

## 1. Entscheidungen

| Thema | Entscheidung |
|---|---|
| Laufzeit | .NET 10, ASP.NET Core (Kestrel), Ziel `net10.0`, Windows x64, Linux x64/arm64 (glibc ≥ 2.38: Ubuntu 24.04, Debian 13), Container |
| Führende Ablage | **Datenbank.** SQLite als Vorgabe (läuft sofort, ein Server), PostgreSQL für größere Umgebungen und mehrere Knoten. Ein SQL-Text für beide |
| Plakette | git-Submodul `external/plakette` auf einem Release-Tag, Projektreferenz auf `Plakette.Core`. Nur `public`-Schnittstellen, keine Änderung im Submodul |
| Oberfläche | statische ES-Module ohne Build-Schritt, eingebettet, strenge CSP. Alles, was die Oberfläche kann, geht über dieselbe HTTP-API |
| Texte | JSON-Sprachdateien (en, de, es, fr, zh-Hans) für Oberfläche und Server. Der Server liefert Fehler als Code + Schlüssel + Werte; einen fertigen Satz gibt es zusätzlich (`message`, `POST /client/texts`) nur für Programme ohne eigene Texte |
| Druckweg | direkt vom Server (TCP 9100, TLS, LPR, CUPS unter Linux) oder über den Agenten eines Computers an einem anderen Standort (dieselben Wege, dazu Warteschlangen von Windows). Verbindungen baut nur der Agent auf |
| Automatik gestalten | im Browser, als Formular (Quelle → Zuordnung → Druck) |
| Nach dem ersten gesendeten Byte | keine automatische Wiederholung, keine Umleitung. Lieber „unklar“ melden als doppelt drucken |
| „Gesendet“ und „gedruckt“ | getrennte Zustände. „Gedruckt“ nur mit Bestätigung des Druckers |

## 2. Projekte

```
external/plakette/            Submodul
src/Setzerei.Core/            Logik ohne ASP.NET: Daten, Module, Druckweg
src/Setzerei.Devices/         was Server und Agent teilen: Übertragungswege, Zustandsabfrage, Protokoll, Fehler, Datenordner, Dienst (Namensräume von Setzerei.Core)
src/Setzerei.Agent/           Programm für andere Computer: Verbindung zum Server, Freigaben, Tagebuch des Sendens
src/Setzerei/                 Host: Endpunkte, Anmeldung, Befehlszeile, wwwroot
src/Setzerei.Client/          .NET-Paket für Programme (Plakette), ohne Abhängigkeiten, ohne Bezug auf Core
tests/Setzerei.Tests/         xUnit (Core, HTTP über TestHost, Druck gegen Simulator)
tests/ui/                     node --test (Sprachdateien, statische Regeln, reine Hilfen)
tests/e2e/                    node --test mit playwright-core gegen den echten Server, headless mit installiertem Browser
packaging/                    Dockerfile, compose-Beispiel, systemd-Einheiten für Server und Agent, Kurzprüfung der Pakete
tools/                        dev/postgres.ps1, screenshots/
docs/                         englische Doku
```

Ordner und Namensräume in `Setzerei.Core` je Modul, gleichnamig in `src/Setzerei/Api/<Modul>/` und `wwwroot/ui/pages/<modul>*.js`:

| Modul | Inhalt |
|---|---|
| `Data` | `Db`, Dialekte, Migrationen, Inhaltsspeicher |
| `Security` | Konten, Gruppen, Rollen, Rechte, Sitzungen, API-Zugänge, Geheimnisse, Verzeichnisanmeldung |
| `Audit` | Systemverlauf mit Prüfkette |
| `Library` | Ordner, Dateien, Revisionen, Auschecken, Papierkorb, Suche, Vorschau, Vergleich, Vorlagenprüfung |
| `Approval` | Abläufe, Schritte, Übergänge, Unterschriften |
| `Printers` | Drucker, Gruppen, Profile, Zustand, Suche, Verbund |
| `Computers` | Standorte, Computer mit Agent, Einmalcodes, gemeldete Warteschlangen und Treiber, Weg über den Agenten |
| `Printing` | Auftragsannahme, Druckdaten, Warteschlangen, Senden, Nachdruck |
| `History` | Verlauf, Ereignisse, Ansichten, Export |
| `Reports` | Tageszahlen, Berichte, Startseite, Archiv |
| `WebApps` | Web-Anwendungen (Entwurf und veröffentlichter Stand), Berechtigte mit eigenen Druckern und Werten, Arbeitsplätze, Kurzcodes und Ausweise, Einmal-Links |
| `Variables` | globale Variablen, Datenverbindungen, Ersetzungen |
| `Automation` | Automatiken: Quellen, Aufbau der Daten, Druck, Rückmeldung; Ausführungen |
| `Clients` | Netzlaufwerk (WebDAV), Beobachten, Verträglichkeit mit Programmen |
| `Operations` | Einstellungen, Mail, Alarme, Hinweise, Sicherung, Aufgaben |
| `Exchange` | Abgleich zwischen Servern, Archive der Ablage, Übernahme von Beständen aus Plakette |

## 3. Daten

**Ein SQL für beide Datenbanken.** Deshalb nur diese Spaltenarten:

- Kennungen `TEXT`: UUIDv7 als 32 Hex-Zeichen (`Ids.New()`), zeitlich sortierbar.
- Zeiten `BIGINT`: Unix-Millisekunden UTC. In C# `DateTimeOffset` nur an den Rändern (`Clock.Now`, `TimeProvider` überall, nie `DateTime.Now`).
- Wahrheitswerte `INTEGER` 0/1, Aufzählungen als kleingeschriebener Text, Listen und Werte als JSON in `TEXT`, Binärdaten `{BLOB}` (Platzhalter im DDL, der Dialekt setzt `BLOB` bzw. `BYTEA`).
- Namen eindeutig ohne Groß-/Kleinschreibung über eine Spalte `name_key` (`NameKey.Of(name)`: NFKC, `ToLowerInvariant`, getrimmt) mit Index; nie `COLLATE`.
- Die Reihenfolge von Namen in Listen kommt von der Datenbank: SQLite nach Codepunkten, PostgreSQL nach seiner Sortierung. Geblättert wird auf beiden lückenlos; kein Code verlässt sich auf eine bestimmte Reihenfolge.
- Veränderbare Tabellen tragen `created_at, created_by, updated_at, updated_by, version`. `version` steigt bei jeder Änderung und ist nach außen der `ETag`; Schreiben mit veralteter Fassung ergibt 409 (`common.changed`).

Zugriff über `Db` (Dapper, Apache-2.0): `ReadAsync(fn)`, `WriteAsync(fn)` (Transaktion; SQLite `BEGIN IMMEDIATE` mit einem Schreiber und WAL, PostgreSQL `READ COMMITTED` mit Wiederholung bei 40001/40P01). Beanspruchen von Arbeit nur über `UPDATE … WHERE id = (SELECT …) RETURNING …` bzw. bedingtes `UPDATE` mit Prüfung der Zeilenzahl. **In einer Schreibtransaktion wird nie gerendert, gesendet oder auf das Netz gewartet.**

**Migrationen:** je Modul Klassen mit `IMigration { string Module; int Number; string Name; string Sql; }`, automatisch gefunden, je Modul fortlaufend, in Modul-Reihenfolge der Tabelle oben, nur anfügen, nie ändern. Tabelle `schema_migrations`. Alle ausstehenden laufen in einer Transaktion: Scheitert eine, bleibt der alte Stand vollständig.

**Zurückspielen:** Ein alter Stand enthält Sitzungen, Alleinrechte und offene Arbeiten, die es nicht mehr gibt. Jedes Modul mit solchen Daten meldet ein `IRestoreCleanup` an (`services.AddRestoreCleanup<T>()`); es läuft genau einmal, bevor irgendein Dienst arbeitet – nach `restore` beim nächsten Start (Merker `restore.pending`), nach `pg_restore` über `restore --after-pg-restore`. Warteschlangen halten dabei alle offenen Druckaufträge an (`held`), statt sie erneut zu senden.

**Inhaltsspeicher** `IContentStore`: Ablage nach SHA-256, unveränderlich, Vorgabe in der Datenbank. `Prepare(bytes)` rechnet Prüfsumme und Packen **vor** der Transaktion, `PutAsync(tx, prepared) → sha256` schreibt nur noch, `GetAsync(sha256)`. Aufräumen über Verweiszählung in den Aufgaben.

## 4. Grundbausteine, die das Fundament liefert

Module benutzen diese, sie bauen nichts davon nach.

```csharp
public interface IModule {                         // je Modul eine Klasse, per Reflexion gefunden
    string Name { get; }                           // „library“
    void AddServices(IServiceCollection services, SetzereiOptions options);   // Core
}
public interface IApiModule { void Map(IEndpointRouteBuilder api); }           // Host, Gruppe /api/v1

public sealed record Actor(string? UserId, string DisplayName, ActorKind Kind, string? Address, string? ApiClientId);
public interface IAccess {                         // je Anfrage
    Actor Actor { get; }
    bool Has(string permission);                   // Permissions.PrintersManage …
    bool HasFolder(string? folderId, FolderRight right);
    bool HasPrinterGroup(string? groupId, PrinterRight right);
    void Require(string permission);               // wirft ApiException 403; ebenso RequireFolder, RequirePrinterGroup (404, wenn unsichtbar)
    RightScope Folders(FolderRight right);         // sichtbarer Teil für Listenabfragen; ebenso PrinterGroups
}
public interface IAuditLog {
    Task AppendAsync(DbTx tx, Actor actor, AuditEntry entry);                  // in derselben Transaktion wie die Änderung
    Task WriteAsync(Actor actor, AuditEntry entry, CancellationToken ct);      // ohne Änderung: Anmeldung, Export, abgewiesener Zugriff
}
public interface ISecretProtector { string Protect(string purpose, string plain); string Unprotect(string purpose, string cipher); }
public interface IEventHub {                                                   // → SSE /api/v1/events?topics=…
    void Publish(string topic, object data, EventScope? scope = null);         // scope: wer die Meldung sehen darf (Ordner, Druckergruppe, Person)
    void PublishAfter(DbTx tx, string topic, object data, EventScope? scope = null);   // erst nach dem Commit, bei Abbruch nie
}
public interface ISettings { Task<T> GetAsync<T>(string key) … }               // Bereichsobjekte, mit Vorgaben und Prüfung
public interface IScheduledTask { string Name; TimeSpan Interval; DateTimeOffset NextRun(DateTimeOffset lastStart); Task RunAsync(CancellationToken ct); }  // genau ein Knoten (Lease); NextRun nur für feste Uhrzeiten überschreiben
public interface IPreviewRenderer …                                            // begrenzte Gleichzeitigkeit, Zwischenspeicher
```

**Fehler:** `ApiException(status, code, key, args)`. Antwort immer `{ "error": { "code": "SET-2003", "key": "library.locked", "args": {…}, "fields": {…}?, "message": "…" } }`; `message` ist derselbe Satz in der Sprache von `Accept-Language`. Nummernkreise: 1000 Allgemein/Anmeldung, 2000 Ablage, 2500 Freigabe, 3000 Drucker, 3500 Druck, 4000 Verlauf/Berichte, 5000 Webanwendungen, 6000 Variablen/Automatik, 7000 Betrieb, 7500–7599 Abgleich und Übernahme, 8000 Programme und Netzlaufwerk. 1900–1919 gehören der Oberfläche (Fehler, die den Server nie erreicht haben); der Server vergibt sie nicht. Alle Codes in `docs/error-codes.md`.

**Listen:** `GET …?q=&filter.<feld>=&sort=-created&limit=100&cursor=…` → `{ items, next, total? }`. Blättern über Schlüssel, nie OFFSET bei Verlaufsdaten. `limit` höchstens 500.

**API-Regeln:** Pfade und Felder englisch, `camelCase`; Zeiten ISO 8601 UTC; Schreiben mit `If-Match` (oder Feld `version`); wiederholbare Annahme über `Idempotency-Key`. OpenAPI unter `/api/v1/openapi.json`, erzeugt.

## 5. Sicherheit

- **Anmeldung:** eigene Konten (PBKDF2-SHA512, je Konto Salz, Kosten im Hash gespeichert), Verzeichnis (LDAP) und OpenID Connect. Gleiche Antwort und gleiche Dauer bei unbekanntem Konto. Fehlversuche zählen je Konto **und Adresse** (IPv6: /64), auch bei erneuter Anmeldung und beim Kennwortwechsel; ist die Grenze erreicht, wartet die Adresse, nicht das Konto – sonst könnte jeder andere aussperren. Falsche API-Schlüssel zählen getrennt. Das eigene Kennwort ändert nur, wer das bisherige kennt.
- **Anmeldedienste:** beliebig viele nebeneinander, Schnittstellen `IPasswordLoginProvider`, `IRedirectLoginProvider`, `ISignOutProvider`. LDAP mit eigenem schlanken Client (`Security/Ldap`), weil `System.DirectoryServices.Protocols` unter Linux die native OpenLDAP-Bibliothek braucht; nur LDAPS oder StartTLS mit geprüftem Zertifikat, unverschlüsselt nur zum eigenen Rechner. OpenID Connect mit Authorization Code und PKCE, eigene Prüfung der ID-Token (`Security/Oidc`), nur Signaturen mit öffentlichem Schlüssel. Konten gehören zu genau einem Dienst und werden an ihrer unveränderlichen Kennung erkannt, nie am Namen. Rechte entstehen nur hier: über verknüpfte Gruppen und Anfangsrollen. Der Abgleich (nur LDAP mit Dienstkonto) sperrt, legt aber niemanden an, und bricht ab, wenn er unglaubhaft viele sperren würde.
- **Notzugang:** Ein aktiver Administrator mit örtlichem Konto bleibt immer; Konten von Anmeldediensten zählen dabei nicht.
- **Programme** (Plakette) melden sich mit einem Gerätecode an, den die Person im Browser bestätigt (`/client/…`). Je Person, Programm und Rechner ein Zugang: Zugriffsschlüssel eine Stunde, Erneuerungsschlüssel einmalig. Weitreichende Rechte (`Elevated`) gelten für Programme nie.
- **Geräte am Netzlaufwerk** (`Security/DeviceKeys`): Ein Laufwerk kann keinen Browser öffnen, deshalb bekommt jedes Gerät ein eigenes, vom Server erzeugtes Kennwort. Es gilt nur unter `/dav`, dort gilt das Kontokennwort nie. Gespeichert als SHA-256, widerrufbar, mit Ablauf; Fehlversuche zählen je Adresse, und abgewiesene Anmeldungen stehen gedrosselt im Systemverlauf. Rechte wie bei Programmen, bei jeder Anfrage neu. `/dav` antwortet nur über TLS oder örtlich und lehnt ab, was ein Browser schickt.
- **Sitzung:** zufälliger Schlüssel (32 Byte), in der Datenbank nur als SHA-256. Cookie `HttpOnly`, `SameSite=Strict`, `Secure` bei HTTPS. Leerlauf- und Höchstdauer einstellbar. Rechteänderung wirkt sofort. Eine neue Anmeldung beendet die vorige Sitzung desselben Browsers.
- **Beschränkte Sitzung** (`SessionLimit`): am Arbeitsplatz und nach einem Einmal-Link. Sie trägt keine Rechte und erreicht nur Endpunkte mit `Except(EndpointExceptionKind.LimitedSession)`, alles andere ist 403 `security.limitedSession`. Neue Endpunkte sind damit von selbst gesperrt. Sie endet mit der Zulassung des Geräts. Kurzcodes gelten nur an zugelassenen Geräten, stehen als HMAC mit dem Hauptschlüssel in der Datenbank und haben eine eigene Drossel je Arbeitsplatz; die Fehlversuche stehen in der Datenbank, die Sperre lässt sich aufheben.
- **Gemeinsames Gerät** (`ClientInfo.Device`): Auch eine Anmeldung mit allen Rechten an einem Arbeitsplatz endet nach dessen Leerlaufzeit. Der Arbeitsplatz kann sie ganz ausschließen.
- **Herkunft einer Anfrage:** Der `Host` muss zu diesem Server gehören (IP-Adresse, `localhost`, Rechnername, `urls`, `allowedHosts`, öffentliche Adresse), sonst 400 (`common.unknownHost`) – gegen DNS-Rebinding. `X-Forwarded-…` gilt nur von `trustedProxies` und nur über `proxyHops` Stationen (Vorgabe 1). Was ein Proxy weiterreicht, zählt nie als „eigener Rechner“, auch nicht mit der Adresse `127.0.0.1`.
- **Schreibende Browseranfragen** brauchen `X-Setzerei: 1` und einen passenden `Origin`. API-Zugänge: `Authorization: Bearer`, ohne Cookie; Schlüssel nur einmal sichtbar, gespeichert als SHA-256.
- **Erste Einrichtung:** Ohne Konto zeigt der Server nur den Einrichtungsassistenten; er verlangt den Einrichtungscode aus Konsole/Protokoll/Datei `einrichtungscode.txt`. Vorgabe ist `127.0.0.1:9320`; andere Adressen nur über Einstellung. Unverschlüsselt über Rechnergrenzen: deutlicher Dauerhinweis.
- **Jede Antwort:** CSP `default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' blob: data:; connect-src 'self'; font-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'`, `nosniff`, `Referrer-Policy: no-referrer`, über HTTPS `Strict-Transport-Security` (abschaltbar mit `https.hsts`). Heruntergeladene Dateien immer als `attachment`.
- **Computer mit Agent:** Ein Einmalcode (zwölf Zeichen, als SHA-256 gespeichert, höchstens eine Woche gültig) tauscht sich gegen einen Schlüssel (`stc_…`, 32 Byte, ebenfalls nur als SHA-256). Eine eigene Drossel (zehn Fehlversuche je Adresse, hundert insgesamt je Minute) greift vor jedem Blick in die Datenbank und lehnt dann auch richtige Codes ab. Der Schlüssel gilt nur unter `/api/v1/agent` und nur für diesen Computer; Sperren und neues Verbinden wirken sofort. Am Computer liegt er unter Windows mit DPAPI verschlüsselt, sonst durch die Rechte des Ordners geschützt. Der Agent verlangt HTTPS mit gültigem oder festgelegtem Zertifikat. Was er ansprechen darf, steht in seiner eigenen `agent.json`; der Server kann es weder ändern noch umgehen, und das Protokoll kennt keinen Auftrag für Dateien, Programme oder andere Ziele.
- **Rechte** prüft der Dienst in Core, nicht nur der Endpunkt. Was jemand nicht sehen darf, ist 404, nicht 403.
- **Vorlagen sind feindliche Eingaben.** `TemplateGuard` prüft beim Hochladen und vor jedem Drucken/Vorschauen: keine Datei- oder Netzzugriffe des Servers aus Vorlagen (verknüpfte Dateien, Bildpfade, CSV/SQLite-Pfade, eigene SQL-Ziele) außer über freigegebene Datenverbindungen und Dateien derselben Ablage. `DataContext.ReadFile` wird je Auftrag ersetzt, `PathGuard` steht auf `Deny`. Grenzen für Größe, Etikettenzahl, Laufzeit, Bildfläche.
- **Ausgehende Verbindungen** (Drucker, Webhook, Datenbank, LDAP) nur zu Zielen, die ein Verwalter eingetragen hat. Interne Adressen und `127.0.0.1` sind dabei erlaubt, denn dort stehen Drucker und andere Systeme; die Rechte dafür sind entsprechend zu vergeben.
- **Datenverbindungen** haben keine eigenen Rechte: Wer Vorlagen speichern darf, kann über jede eingeschaltete Verbindung lesen, was ihr Datenbankkonto darf. Die Grenze ist dieses Konto (`docs/data-connections.md`).
- **Keine Absturzschleifen** (`Operations/WorkAttempts`): Ein voller Stapel oder ein Fehler in einer nativen Bibliothek beendet den Prozess, ohne dass ein `catch` läuft. Arbeit an fremden Inhalten, die nach einem Neustart von selbst weitergeht oder gleich wieder angefragt wird, steht deshalb vor dem Beginn in `work_attempts` und verschwindet am Ende daraus. Nach zwei Ausfällen wird sie mit SET-7022 abgelehnt, bis eine andere Fassung des Programms läuft; der Rest eines Laufs geht weiter. Wer bei einem Ausfall dabei war, arbeitet danach allein, damit nur die Ursache auf zwei kommt. Automatiken zählen in `automation_runs.begun`. Aufträge in der Warteschlange sind fertige Daten und werden nicht neu gerechnet; ein unterbrochenes Senden ist `unclear` und beginnt nie von selbst neu. Neue Hintergrundarbeit an fremden Inhalten läuft durch `WorkAttempts`.
- **XML von außen** liest nur `SafeXml`: ohne DTD und mit einer Tiefe, die feststeht, bevor ein Baum entsteht.
- **Geheimnisse** verschlüsselt (AES-256-GCM, Hauptschlüssel aus Datei `schluessel` mit engen Dateirechten oder `SETZEREI_MASTER_KEY`), nie in Antworten, Protokollen oder im Systemverlauf.
- **Datenordner:** Zugriff nur für das eigene Konto, Administratoren und System. Bei einem vorhandenen Ordner prüft der Start Besitzer und Rechte, entfernt allgemeine Gruppen und lehnt fremde Ordner ab (`FolderGuard`); was sich nicht ändern lässt, ist ein Dauerhinweis.
- **Systemverlauf:** fortlaufende Nummer und SHA-256-Kette über den Vorgänger; nur anfügen; `setzerei audit verify`. Das Kettenende trägt ein Siegel (HMAC aus dem Hauptschlüssel), dazu ein gesiegelter Merker des zuletzt geprüften Stands: Wer nur die Datenbank ändern kann, kann den Verlauf nicht unbemerkt kürzen oder neu berechnen. Ein falsches Siegel heilt nie von selbst. Nummer und Prüfsumme des Endes stehen bei jedem Start und jeder Prüfung im Protokoll.

## 6. Rechte

`Permissions` ist die eine Liste (Schlüssel, Bereich, Beschreibungsschlüssel). Mehrere Rollen: Vereinigung. Mitgelieferte Rollen: Administrator, Gestalter, Prüfer, Freigeber, Bediener, Betrachter; änderbar außer Administrator. Der letzte aktive Administrator mit örtlichem Konto kann weder gelöscht noch gesperrt noch entmachtet werden.

Kommt mit einer Aktualisierung ein neues Recht dazu, bekommt es nur die Administratorrolle von selbst. Andere Rollen, auch mitgelieferte, bleiben in bestehenden Installationen unverändert: Eine Aktualisierung erweitert nie still die Rechte von Menschen.

- **Allgemeine Rechte** je Bereich: Ablage, Freigabe, Drucker, Druck, Verlauf (eigene Einträge / alle / Werte sehen / Nachdruck), Berichte, Webanwendungen, Automatik, Variablen, Benutzer, Verwaltung (Einstellungen, Alarme, Archiv, Sicherung, Abgleich), Programmzugang.
- **Ordnerrechte** je Rolle: `see`, `read`, `readDrafts`, `write`, `delete`, `print`, `manage`. Vorgabe der Rolle, je Ordner überschreibbar; die Ausnahme ersetzt den geerbten Satz und gilt für Unterordner.
- **Druckergruppenrechte** je Rolle: `see`, `print`, `jobs`, `control`, `manage`; ebenso mit Vererbung.

## 7. Ablage

Datei → Revisionen `haupt.neben` (`1.0`, `1.1`; bei Ordnern mit Freigabeablauf wird die Veröffentlichung zur Hauptrevision). Auschecken sperrt für andere; Einchecken mit Kommentar; Verwerfen; fremde Sperre lösen nur mit Recht `manage`. Umbenennen/Verschieben ändert keine Revision. Löschen → Papierkorb → endgültig (Recht). Wer kein `readDrafts`/`write` hat, bekommt in Ordnern mit Ablauf nur die veröffentlichte Revision und keine stillgelegten Dateien. Stilllegen und Aktivieren (Recht `manage`) geht in jedem Schritt der Freigabe, mit Grund.

Dateiarten: `.plakette` (geprüft, Vorschau, Variablen, Vergleich), Bilder, Schriften, Daten (`.csv`), beliebige andere Dateien als Anhang ohne Vorschau.

`ILibrary.GetForPrintAsync(access, fileIdOrPath, revision?)` liefert Bytes, Revision, `TemplateHash` und den Kontext für `TemplateGuard`. Nur darüber kommen Druck, Vorschau, Web-Druck und Automatik an Vorlagen. Zahlen, Beträge und Daten im Etikett folgen in Vorschau und Druck der Vorgabesprache des Servers (`GeneralSettings.LabelCulture()`).

Plakette liest Dateien von Datenquellen nur vom Datenträger. Dafür legt `TemplateSandbox` die nötigen Dateien der Ablage in einen eigenen Ordner je Vorgang, der danach verschwindet; alle Pfade der Vorlage zeigen dorthin.

**Verwendet in:** Module, die auf Vorlagen, Drucker oder Daten verweisen (Web-Anwendungen, Arbeitsplätze, Automatiken, Datenverbindungen, Abgleich mit Ordnern und Zuordnungen), melden eine `IUsageSource` an; `UsageService` sammelt sie für die Seiten und für die Warnung vor dem Löschen, Stilllegen und Umbenennen. Ausgewählte Verweise sind Kennungen und überstehen das Umbenennen, Namen in Automatiken nicht (`UsageVia.Name`). Verweise verhindern das Löschen nicht: Was dann fehlt, sagt die Anwendung oder die Ausführung. Gezählt wird alles, genannt nur, was die Person sehen darf.

**Noch gebraucht:** Module, die eine bestimmte Fassung festhalten (Druckaufträge; der Abgleich für das, was von anderswo stammt oder einem anderen Server schon angeboten wurde), melden eine `IRevisionUse` an. Beides, was Fassungen verschwinden lässt, fragt sie alle: das Zusammenfassen schnell folgender Speicherungen am Netzlaufwerk und das Aufräumen alter Entwürfe. Letzteres entfernt nie Veröffentlichtes, die neueste Fassung oder etwas in Freigabe. Von selbst läuft es nur, wenn `library.general.keepDrafts` über 0 steht.

**Schreibschutz von außen:** `ILibraryProtection` sagt, ob ein Ordner oder eine Datei einem anderen Server gehört. Ablage, Verschieben und Papierkorb fragen sie in ihrer Transaktion; geschützt heißt für Menschen und Programme 409, nur das System selbst schreibt.

**Änderungen** (`LibraryChangeLog`): Jede Transaktion schreibt als Letztes vor dem Commit, was sie an Dateien und Ordnern geändert hat, mit einer Nummer aus einem gemeinsamen Stempel. So steigt die Nummer in der Reihenfolge der Transaktionen, und wer nach einer Nummer fragt, verpasst nichts. Programme (`GET /library/changes`) und das Beobachten lesen nur das. Was nur Entwürfe betrifft, erfährt nur, wer sie sehen darf. Verschobenes steht am alten und am neuen Ort; bei Ordnern gilt für den alten Eintrag (`departed`), wer ihn dort je Rolle sehen durfte.

**Fassungen aus Programmen:** Speichert dasselbe Gerät derselben Person kurz darauf noch einmal, ersetzt `RevisionWriter` die letzte Fassung, statt eine neue anzulegen (`ProgramSave`, `RevisionOrigin.Saved`, Anzahl in `saves`). Nur, solange niemand sie gebraucht hat: nicht freigegeben, in der Freigabe unberührt (`IApprovalGate.IsUntouchedAsync`), nicht gedruckt oder sonst verwendet (`IRevisionUse`). Im Systemverlauf steht jedes Speichern.

**Suche** nach dem Inhalt von Vorlagen geht über gewöhnliche Filter der Liste; `feld:wert` im Suchtext ist dasselbe (`LibrarySearch`). Wer Entwürfe nicht sehen darf, findet nur, was in der veröffentlichten Fassung steht.

### Netzlaufwerk

`/dav` ist WebDAV (RFC 4918, Klassen 1 und 2) in eigener Umsetzung: `Hosting/WebDav` und `DavXml` sprechen das Protokoll, `Clients/DriveService` entscheidet, was gemeint ist, und ruft dafür nur die Dienste der Ablage auf. Rechte, `TemplateGuard`, Freigabe und Systemverlauf gelten dadurch ohne Ausnahme.

- **Schreibschutz:** Was einem anderen Server gehört (`ILibraryProtection`), lehnt das Laufwerk mit 423 ab, bevor ein Programm Zeit in eine Änderung steckt: schon beim Sperren, ebenso Speichern, Löschen, Verschieben und neue Ordner darin. Der Grund steht bei den abgelehnten Speicherungen. Wer vor dem Schutz ausgecheckt hat, behält seinen Zwischenstand; der Abgleich lässt die Datei liegen und nennt sie.

- **Hilfsdateien** (`DriveNames`) kommen nie in die Ablage. Sie liegen je Person in `clients_scratch`, begrenzt in Zahl und Größe, und verschwinden nach einem Tag. Leere neue Dateien sind Platzhalter, bis Inhalt kommt. Kopiert ein Programm eine Datei der Ablage in eine Hilfsdatei, merkt sich diese ihre Herkunft; bekommt sie einen richtigen Namen, prüft `TransferService.RequireCopyableAsync` wie bei einer Kopie. So führt kein Umweg an der Freigabe vorbei.
- **Speichern über Umbenennen:** Legt ein Programm das Original beiseite, ist es nur für diese Person verschwunden (`Gone`, zehn Minuten). Kommt etwas an seine Stelle, wird daraus eine Fassung derselben Datei. Löscht es das Original, holt `TrashService.ReviveAsync` es binnen 15 Minuten aus dem Papierkorb und setzt es fort. Darf die Person nicht löschen, wird ihr Löschen nur dann zum Beiseitelegen, wenn eine passende Hilfsdatei (`DriveNames.BelongsTo`) danebenliegt.
- **Verschieben über eine Datei** speichert das Ziel und löscht die Quelle in einer Transaktion (`ProgramSave.With`). Ordner lassen sich nicht umbenennen, solange darin eine Datei offen ist. Papierkörbe von Dateimanagern lehnt das Laufwerk ab, damit sie richtig löschen.
- **Sperren = Auschecken.** Solange die Sperre besteht, ist jedes Speichern ein Zwischenstand; mit ihrem Ende wird daraus eine Fassung. Abgelaufene Sperren beendet die Aufgabe `clients.drive`.
- **Verlangt der Server Kommentare,** bleibt der Zwischenstand ausgecheckt liegen, bis die Person im Browser eincheckt.
- **Abgelehntes** steht mit Grund auf der Seite „Mit Programmen verbinden“, weil Programme ihn selten zeigen. Fertige Sätze aus Plakette liegen je Sprache vor (`LocalizedText.ByLanguage`), denn gelesen werden sie später.

### Programme

`src/Setzerei.Client` enthält eigene Typen und keinen Verweis auf Core: Es muss mit älteren und neueren Servern umgehen, unbekannte Felder übergehen und unbekannte Werte als `Unknown` lesen. `ClientPackageTests` prüft es gegen den echten Server. Gepflegt wird es hier; Plakette enthält eine Kopie, die `ClientCopyTests` mit dem Stand des Submoduls vergleicht. Weil sie öffentlich ist, stehen in dem Ordner keine Verweise auf Dokumente dieses Repositorys. `ApiVersion` steigt nur bei unverträglichen Änderungen; Neues steht in `features`.

Schnittstelle: `docs/api-library.md`, `docs/network-drive.md`, `docs/client.md`.

## 8. Freigabe

Ablauf = Schritte (Status `inWork`, `locked`, `published`; Unterschrift nötig; Mailempfänger) und Übergänge (Rollen, zeitgesteuert, Kommentarpflicht, andere Person: nein / letzter Wechsel / ganzer Durchlauf – Vorgabe ganzer Durchlauf). Mitgeliefert: „Einfache Freigabe“, „Prüfung und Freigabe“, „Freigabe mit Rücknahme“; sie lassen sich anpassen und kopieren, nicht löschen. Ein Ordner erbt, hat einen eigenen oder ausdrücklich keinen Ablauf. Freigaben lassen sich serverweit abschalten: Neues ist dann sofort druckbar, Angefangenes lässt sich zu Ende führen.

- **Zustand** hängt an der Revision, nicht an der Datei: Bearbeiten einer veröffentlichten Datei erzeugt eine neue Nebenrevision im Anfangsschritt; die veröffentlichte bleibt druckbar, bis die nächste sie ablöst. Eine Datei hat deshalb höchstens zwei Zustände, Entwurf und freigegebene Fassung. Gesperrte Schritte verhindern Speichern, Auschecken und Zurücksetzen.
- **Druck:** `IApprovalGate` ist die einzige Stelle, die „druckbar“ beantwortet: bei der Annahme, beim Nachdruck und unmittelbar vor dem Senden. Gedruckt wird nur die veröffentlichte Revision, auch wenn eine andere ausdrücklich genannt ist. Ausnahme ist der Probedruck des neuesten Entwurfs mit `readDrafts`, wenn die Einstellung ihn erlaubt; Vorschaubilder sind immer erlaubt, Druckdaten daraus nicht. Eine vorgemerkte Rücknahme gilt ab ihrer Minute, auch wenn der Server sie noch nicht ausgeführt hat.
- **Vier Augen:** „Ganzer Durchlauf“ schließt alle aus, die seit der letzten Freigabe beteiligt waren, auch mit einem Entwurf. Die Regel gilt auch für Administratoren; API-Zugänge zählen nie als zweite Person.
- **Unterschrift** = erneute Anmeldung + Bedeutung, gebunden an Revision und Inhalt-Hash. `IReauthentication` kennt zwei Wege: Kennwort (eigene Konten und Verzeichnis) und erneute Anmeldung beim Anbieter in einem eigenen Fenster (OpenID Connect; `prompt=login`, `max_age=0`), deren Nachweis als kurzlebiges Cookie genau einmal gilt. Eine Anmeldung reicht für mehrere Dateien, unterschrieben wird jede einzeln.
- **Bilder und Daten** gehören zur Freigabe: Beim Freigeben (geplant: beim Vormerken) hält `approval_files` zu jedem festen Pfad der Vorlage Fassung und Inhalt fest; Vorschau und Druck der freigegebenen Revision nehmen genau diese. Wer entscheidet, schickt die Kennzahl der gezeigten Dateien mit (`filesStamp`, sonst 409). Ob die Datei noch da ist und der Handelnde sie sehen darf, zählt weiter im Augenblick des Drucks. Was damals fehlte, druckt später nur, wenn sein Ordner selbst einen Ablauf hat. Von einem neuen Ablauf Übernommenes hält eine Aufgabe binnen einer Minute fest. Neue Bilder gelten nach einer neuen Freigabe; dafür erzeugt das Zurücksetzen auf die freigegebene Revision eine inhaltsgleiche neue. Pfade aus Werten und Datenverbindungen umfasst die Freigabe nicht; der Dialog sagt das vor der Entscheidung.
- **Geplantes** steht an der Revision und führt eine Aufgabe aus; eine neue Revision oder ein anderer Wechsel streicht es. Verspätetes wird nachgeholt und gekennzeichnet, nach einer Rücksicherung nur Rücknahmen. Eine geplante Veröffentlichung findet nur statt, wenn die planende Person sie nach den heutigen Regeln noch so vormerken dürfte (Konto aktiv, Rolle, Vier Augen, Unterschrift unter den heutigen Satz); sonst wird sie mit Grund gestrichen und die Person benachrichtigt, bei einer Änderung am Ablauf sofort, sonst zum Zeitpunkt. Rücknahmen und Rückgaben finden immer statt.
- **Geänderter Ablauf:** Laufende Freigaben folgen ihm. Steht noch etwas in einem entfallenden Schritt, verlangt der Server ein Ziel (409). Wer einen Stand schreibt, hält vorher den Stempel `approval.workflows` geteilt (`WorkflowStore.HoldAsync`, `{SHARE}`), wer Abläufe oder Zuordnungen ändert, ausschließlich; erst danach kommen Sperren auf Dateien. Unterschrieben wird nur mit der Fassung des Ablaufs, die die Person gesehen hat (`workflowVersion`, sonst 409).
- **Verschieben** hebt die Freigabe nicht aus: Entwürfe verlassen einen Ordner mit Ablauf in einen ohne nur mit `manage` im bisherigen Ordner, Freigegebenes kommt in einen Ordner mit anderem Ablauf nur mit `manage` dort, sonst 409. Dasselbe gilt für verschobene Ordner und den Papierkorb. Ein Ordner, der selbst oder in einem Unterordner eine andere Einstellung mitbringt als am Ziel gilt, kommt dorthin nur mit `manage` am Ziel, auch leer.
- **Kopieren** nimmt eigene Einstellungen der Ordner mit; unter einem Ablauf bleiben abweichende nur mit `manage` am Ziel, sonst erbt die Kopie. Entwürfe kopiert in einen Ordner ohne Ablauf nur, wer ihren Ordner verwaltet; einen Ordner ganz oder gar nicht.
- **Mails** entstehen nach der Transaktion des Wechsels und gehen an die, die als Nächstes entscheiden können, an eine feste Liste oder an niemanden; mehrere Dateien auf einmal ergeben eine Mail je Person.

**Web-Anwendungen und Automatiken** fragen dieselbe Stelle. Nichts wird beim Veröffentlichen oder Aktivieren kopiert: Eine neue Freigabe gilt dort sofort, eine Rücknahme ebenso, mit den festgehaltenen Bildern und Daten. `OpenWebApp.Blocked` und der Fehler der Ausführung nennen den Grund. Auf der Druckseite und in der Druck-API bleibt eine nicht freigegebene Vorlage für alle ohne `readDrafts` „nicht vorhanden“; an einer Automatik steht der wahre Grund, sofern ihr Konto im Ordner drucken darf. Eine beschränkte Sitzung kann weder freigeben noch unterschreiben.

Die Ablage kennt nur `IApprovalGate`; ohne das Modul ist jede Revision sofort veröffentlicht. Schnittstelle: `docs/api-approval.md`.

## 9. Drucker und Druckweg

Drucker: Art (`network` 9100, `tls`, `lpr`, `system` CUPS, `group` Verbund, `file` nur für Tests/Demo), Adresse, Sprache und Profil aus Plakette, Auflösung, Gruppe, Zustand, `held`, Umleitung, für Automatik gesperrt. Eine Adresse gehört höchstens einem Drucker. `file` schreibt nach `<Datenordner>/print-files` und fehlt auf Produktivservern.

Ein Verbund hat keine eigene Warteschlange: Der Auftrag geht an ein Mitglied, nach Reihenfolge oder reihum. Wird dieses angehalten oder stillgelegt, übernimmt das nächste bereite Mitglied; Aufträge ohne Verbund warten und nennen den Grund (`PrintJobItem.Wait`). Alle Mitglieder haben dieselbe Sprache und Auflösung; dasselbe gilt für Umleitungen, die höchstens eine Stufe weit gehen. Druckeinstellungen kommen aus dem Etikett, aus eigenen Werten des Druckers oder aus einem Druckprofil; `PrinterInfo.Settings` liefert, was dem Etikett vorgeht.

```
Annahme: prüfen (Recht, Freigabe, Vorlage, Werte, Drucker), Zähler reservieren, Daten erzeugen, Druckdaten speichern → queued
  (alles vor dem Drucker; Fehler = 422. Einen Auftrag gibt es erst mit gespeicherten Druckdaten; vorher bleibt nichts zurück)
Warteschlange je Drucker, genau ein Sender (Lease printing.queue:<Drucker> in der Datenbank)
  queued → sending → sent → printed (nur mit Bestätigung)
                          ↘ unclear (Puffer musste geleert werden, bevor der Drucker bestätigt hat)
         ↘ waiting (Drucker nicht erreichbar/Fehler vor dem ersten Byte: Wiederholung mit wachsendem Abstand)
         ↘ unclear (Abbruch nach dem ersten Byte: nie automatisch wiederholen)
             → printed oder failed, sobald ein Mensch nachgesehen hat (ConfirmPrinted, ConfirmNotPrinted)
         ↘ failed · canceled · held (von Hand, bis zu einem Zeitpunkt, Freigabe zurückgezogen, Sicherung zurückgespielt)
```

**Unmittelbar vor dem Senden** prüft der Sender noch einmal den Stand der Freigabe (`ILibrary.RevisionAsync`, `IApprovalGate.WithdrawnAsync`): War die Revision bei der Annahme veröffentlicht und ist es nicht mehr, wird der Auftrag angehalten. Rechte von Personen prüft nur die Annahme.

**Bestätigung:** `printed` setzt der Sender nur, wenn dasselbe Gerät (`sent_to`) nach dem Senden einen leeren Puffer meldet und dazwischen nie weg war (`IPrinterStatusSource.LastOfflineAsync`); sonst bleibt es bei `sent`. **Verwerfen:** Bricht eine Übertragung mitten in einem Format ab, muss der Puffer des Druckers geleert werden, sonst verschmilzt es mit dem nächsten Auftrag. Zuerst werden in einer Transaktion dieser Auftrag und alle noch unbestätigten desselben Geräts `unclear`, erst danach geht der Befehl hinaus. Ist offen, ob alles ankam, wird vorher gefragt, ob ein halbes Format im Drucker steht.

**Leases** gelten 30 s und werden alle 8 s verlängert. Der Halter verlässt sich nur 22 s nach der letzten gelungenen Verlängerung darauf (`ILease.Lost`) und hört damit auf, bevor ein anderer Knoten übernehmen darf, auch wenn die Datenbank nicht antwortet. Vor dem ersten Byte und beim Speichern des Ergebnisses zusätzlich `AssertHeldAsync(tx)`. Sender und Zustandsabfrage holen die Lease einer Warteschlange mit `ILeases.TryShareAsync`: Innerhalb eines Knotens teilen sie sich dieselbe, frei wird sie, wenn der letzte sie abgibt.

**Weg über einen Computer** (`printers.computer_id`): Der Sender auf dem Server bleibt derselbe; hinter `IRemotePrintTransport` steht statt der Verbindung zum Gerät ein Eintrag in `computer_orders`. Alles läuft über diese Tabelle, nie über den Speicher eines Knotens.

```
offered   angeboten; der Agent holt die Druckdaten, verbindet sich mit dem Drucker
  → ready     der Agent ist bereit, noch kein Byte ist gesendet
  → released  in derselben Transaktion wie Auftrag → sending
  → handed    gespeichert, bevor der Agent „send“ erfährt; ab hier zählt nur noch seine Meldung
  → done · failed (mit started) · abandoned (Computer schweigt länger als SeenUntil + 2 Minuten → Auftrag unclear)
  ↘ cancelled aus offered, ready und released: sicher nichts gesendet
```

Der Agent schreibt den Beginn vor dem ersten Byte in sein Tagebuch (`agent.journal`) und meldet Ergebnisse, bis der Server sie bestätigt; nach einem Absturz meldet er Begonnenes als unklar. Er sendet nie ohne Freigabe und hält nichts vor: Was nicht begonnen ist, muss sich abbrechen und umleiten lassen. Startet der Server neu, während ein Auftrag `handed` ist, wartet der neue Sender mit `ResumeAsync` auf das Ergebnis, statt ihn unklar zu nennen. Kommt es nach `abandoned`, steht es nur im Ablauf des Auftrags. Zustand, Zertifikat, Suche und Puffer fragt derselbe Weg ab (`kind`). Holen darf auf einer langsamen Leitung beliebig lange dauern: Der Agent meldet den Fortschritt (`loaded`) und setzt nach einem Abriss mit `Range` fort; erst drei Minuten ohne Fortschritt beenden den Versuch (`printing.dataStalled`), drei Versuche ohne Fortschritt halten den Auftrag an, damit die Warteschlange weiterläuft. Bricht jemand den Auftrag solange ab, zieht der Sender ihn zurück.

**Zwei Rechner mit einem Schlüssel** (`computers.boot_id`, `rival_id`): Der arbeitende behält seinen Platz. Jeder Start hat eine zufällige `boot_id`; `before` nennt die früheren aus dem Tagebuch. Meldet sich ein anderer Start, während der bisherige als verbunden gilt, beendet der Server dessen offene Anfrage. Fragt er innerhalb von zehn Sekunden wieder, lebt er, und der andere bekommt 409; sonst war es ein Neustart, der übernimmt. Wer den bisherigen nicht kennt, wartet, bis dessen Frist sicher um ist; nach einer Abmeldung übernimmt der Nachfolger sofort. `computer_orders.boot_id` hält fest, wem ein Auftrag übergeben ist: Dessen Ergebnis zählt auch nach einer Ablösung. Anfragen tragen eine steigende `number`; eine überholte bleibt ohne Wirkung.

Beide Seiten nennen älteste und neueste Fassung des Protokolls (`AgentProtocol`), Unbekanntes wird übergangen; ein geänderter Ablauf braucht eine neue Fassung. Fällt ein Computer aus, meldet er sich einmal (`computer.offline`), nicht je Drucker. Bedienung: `docs/agent.md`.

`IPrintService.SubmitAsync(access, PrintRequest)`; `PrintRequest { Template, Revision?, ExpectedRevisionId?, Printer, Quantity, Copies, Values, Records?, Source, JobName?, IdempotencyKey?, Priority, HoldUntil?, Metadata? }`. Nie den globalen `ProductionMonitor` oder `PrintService` von Plakette benutzen; je Auftrag eigene Kopie des Dokuments, `PrintGate.UseSettings(…, local: true)`, `DataContext with { UserName, ComputerName }`. Zähler nie zurückgeben, sobald Druckdaten gespeichert sind.

Druckzustand der Geräte fragt ein eigener Takt ab, nicht der Auftrag, und nur auf dem Knoten, der die Lease der Warteschlange hält; andere lesen ihn aus der Datenbank. Jede Verbindung zum Gerät geht durch `IPrinterStatusSource.TryConnectAsync(lease, …)`. Antwortet ein Gerät nicht, wächst der Abstand der Abfragen bis zu einem einstellbaren Höchstwert. Ein Zustand ohne frische Meldung gilt als unbekannt, nie als bereit. Gesucht wird nur in Netzen, die ein Verwalter eingetragen hat. Beim Neustart: `sending` → `unclear`, außer ein Agent sendet noch (siehe oben). Ob ein Etikett auf das eingelegte Material passt, entscheidet allein `MediaFit`; es ist ein Hinweis und sperrt nichts. Eine Warteschlange anhalten und fortsetzen geht über `IPrinterControl` (umgesetzt von `printers`, dort steht `held`); `printing` ruft es auf und weckt den Sender.

Nachdruck: aus den gespeicherten Druckdaten (byteidentisch) oder neu aus Vorlage und Werten; Grund je nach Einstellung Pflicht; einzelne Etiketten und andere Kopienzahl, soweit die Druckersprache es zulässt; gesperrt, wenn die Freigabe zurückgezogen ist. `IdempotencyKey` gilt wie bei der Annahme: Zweimal geklickt ist ein Nachdruck.

**Druck-API:** `POST /api/v1/print`, `GET /api/v1/templates`, `/templates/{pfad}`, `/status`, `POST /api/v1/zpl` nehmen dieselben Rümpfe an und antworten in derselben Form wie die Druck-API von Plakette (`{ ok, results }`, Fehler `{ ok: false, error }`), damit vorhandene Anbindungen nur Adresse und Schlüssel wechseln. Alles andere folgt Abschnitt 4.

**Dateien statt Druck:** `POST /print/pdf` und `/print/png` nehmen den Rumpf von `/print/jobs` und gehen durch dieselben Prüfungen (Recht, Freigabe, Vorlage, Werte), brauchen aber keinen Drucker. Sie rechnen mit den aktuellen Zählerständen, verbrauchen keine Nummer und stehen nicht im Druckverlauf, nur im Systemverlauf (`pdf.created`, `png.created`). Das PNG ist das Druckraster; mehrere Etiketten kommen als ZIP. Menge, Bildpunkte je Etikett und insgesamt sowie die Dateigröße sind begrenzt (`PrintDataBuilder.MaxPng…`), geprüft vor dem Zeichnen.

**Zähler:** `IGlobalVariables.ReserveAsync(tx, …)` sperrt die Variablen in fester Reihenfolge und schreibt den neuen Stand, bevor gedruckt wird. Vorher mit `ReadAsync` alles prüfen, danach nichts zurückgeben: Lücken sind erlaubt, Doppelte nicht. Es zählen nur Zähler, die auf dem Etikett stehen, immer mit der Daten-Engine von Plakette; `GlobalCounters.Advance` benutzt sie für Nummern ohne Etikett. Reservierungen stehen im Verlauf der Werte (`variables_values`), nicht im Systemverlauf: Sie sind Betrieb, keine Verwaltung.

Nach der letzten Nummer ist ein Zähler verbraucht und bleibt auf ihr stehen: in `variables_globals` und `print_remembered` mit `exhausted`, für Plakette und in Dateien mit einer Wiederholung von −1 (`RepeatState`) bzw. `int.MaxValue` (`RememberedValue`). Weiter geht es erst mit neuen Grenzen, neuem Startwert oder Neubeginn. Bei `ResetOnChangeOf` merkt sich der Stand ein Kennzeichen des letzten Werts (`resetSource`). Druck-API, Automatik und Datensätze setzen einen Lauf fort (`BuildRequest.Follows`): Ein anderer Wert beginnt dort neu, auch von Auftrag zu Auftrag; wer am Bildschirm einzeln druckt, zählt weiter. Einzige Abweichung von Plakette: Ist so ein Zähler zu Ende, beginnt er für denselben Wert nicht noch einmal von vorn, sondern meldet SET-6002.

Fragt ein gemerkter Zähler nach dem Startwert, gilt eine am Bildschirm eingegebene Nummer für einen Auftrag (`BuildRequest.StartsOnce`): War sie ein Nachdruck früherer Nummern, bleibt der Stand. Über Druck-API und Automatik beginnt mit ihr eine neue Reihe. Neu erzeugte Nachdrucke lassen eingegebene Nummern gemerkter Zähler weg und zählen weiter. Die Druckseiten schicken die vorgeschlagene Nummer (`PrintField.NextNumber`) nur mit, wenn jemand sie geändert hat, sonst bekämen zwei offene Masken dieselbe. Zähler über Buchstaben haben höchstens `TemplateLimits.MaxCounterLength` Zeichen, weil in der Transaktion gerechnet wird.

**Gleichheit mit Plakette:** Dieselbe Vorlage mit denselben Werten ergibt Byte für Byte dieselben Druckdaten wie in dem Plakette, dessen Stand das Submodul hat. `PlaketteParityTests` vergleicht beide Wege an den mitgelieferten Beispielen und an Zählern über viele Aufträge. Von Dateien mit mehreren Etiketten druckt der Server das erste und sagt es beim Hochladen.

**Datenverbindungen:** `IDataConnections.OpenAsync` liefert eine Umgebung (`DatabaseContext`), die nur die genannten Verbindungen kennt; Ziel, Anmeldung und Kennwort kommen vom Verwalter, nie aus der Vorlage. Vor dem Laden `Check(document)` aufrufen, außerhalb jeder Transaktion laden, danach freigeben. Dateien kommen über `ILibraryContent` aus der Ablage, nie von einem Pfad des Servers. Welches Ziel gilt, bestimmt die Umgebung des Servers.

Die Vorschau eines früheren Auftrags bekommt Menge und damalige Werte globaler Variablen mit (`PreviewRequest.Quantity`, `.Globals`), damit sie dieselben Nummern zeigt. Gespeicherte Zählerstände kommen über `.Remembered`, die tatsächlich gedruckten Werte über `.Printed` dazu.

**Web-Anwendungen:** `WebAppGate` öffnet eine Anwendung für eine Person und baut dafür einen eigenen `IAccess`, der genau ihre Vorlagen, deren Bilder und Daten sowie die erlaubten Drucker kennt. Damit druckt `WebAppRuntime` über `IPrintService` wie jeder andere (`PrintSource.WebApp`, Herkunft `webapp`). Was jemand veröffentlicht, muss er selbst benutzen dürfen. `PrintRequest.OmitValues` hält die Werte aus dem Verlauf heraus. Nachschlagen und Datensätze liest `IDataConnections.ReadAsync(connectionId, DataQuery)`: Tabelle, Spalten, Bedingungen und Suche als Angaben, nie als SQL-Text; Werte sind immer Parameter. Drei Regeln dazu: Fehlt der Wert einer Bedingung, der feststehen müsste, erscheint nichts, nie alles; nur ein sichtbares, noch leeres Eingabefeld schränkt nicht ein. Kommt ein Wert in mehreren verschiedenen Zeilen vor, wird nur mit der gewählten Zeile gedruckt (`RunInput.Rows`), sonst gar nicht. Wer Bedienern mehr Daten zeigt als bisher, braucht `variables.connections` (`DataScope` vergleicht vorher und nachher). Schnittstelle: `docs/api-webapps.md`.

### Automatik

Eine Automatik (`AutomationDefinition`) ist ein Formular aus Quelle, Aufbau der Daten, Drucken und Rückmeldungen, gespeichert als JSON: einmal als Entwurf, einmal als aktiver Stand. Aktivieren schreibt eine nummerierte Fassung fest. Programmcode gibt es darin nicht, nur Felder, Texte mit Platzhaltern, Formeln von Plakette und Ersetzungstabellen. Gedruckt wird über `PrintJobService` mit den Rechten des eingetragenen Kontos; seine Rechte werden bei jeder Ausführung neu gelesen.

```
Quelle (Ordner, HTTP, TCP, Datenbank, Zeitplan, Postfach)
  → AddAsync: Eingabe und Schlüssel der Abgabe in einer Transaktion      queued     (gleiche Eingabe: duplicate)
  → lesen, zuordnen, alle Aufträge prüfen, Plan speichern                running    (Fehler: failed, nichts gedruckt)
  → Aufträge einreichen, Schlüssel automation:<Ausführung>:<Nummer>      printing
  → alle Aufträge fertig                                                 done · failed · unclear
  → Rückmeldungen, zuletzt die Quelle (Datei verschieben, Merker setzen) acknowledged
```

- **Ein Knoten je Automatik** (Lease `automation.source:<Kennung>`); dort laufen Abholen, Verarbeiten und Abschließen. HTTP nimmt jeder Knoten an. Zwei laufende Automatiken können nicht dieselbe Quelle haben.
- **Höchstens einmal:** Der Plan steht vor dem ersten Auftrag fest, jeder Auftrag hat einen festen `IdempotencyKey`. Nach einem Ausfall wird mit demselben Plan weitergemacht. Reicht die Gültigkeit der Schlüssel dafür nicht mehr, endet die Ausführung als `unclear`. Wiederholt wird nur, solange nichts angenommen ist. Reißt eine Eingabe den Server dreimal mit (`begun`), endet sie als Fehler.
- **Gleiche Eingabe** heißt: gleicher Inhalt, gleiche Angaben aus der Adresse und, soweit die Automatik sie verwendet, gleicher Dateiname, Absender und Betreff (`RepeatRule`). Als gedruckt zählt nur ein Auftrag, der nicht vor dem Druck scheiterte oder abgebrochen wurde.
- **Zeilen einer Datenbank** werden über den ungekürzten Schlüssel (`DataRows.Keys`) geändert oder gelöscht, und nur, wenn er genau eine Zeile trifft (`DataWrite.Single`). Sonst bleibt die Zeile gesperrt und wird nicht noch einmal gedruckt.
- **Eine Störung trifft nur, was gestört ist:** Eine Datei, die sich nicht lesen oder verschieben lässt, wird übersprungen und an der Automatik gezeigt; die übrigen laufen weiter.
- **Zahlen** liest nur `Numbers`; was zweierlei heißen kann, ist ein Fehler. Echte Zahlen aus JSON und Zahlenspalten sind in `ValueRecord` als solche gekennzeichnet.
- **Fehler** enthalten Werte aus Eingaben. Wer Werte nicht sehen darf, und der Ereignisverlauf, bekommen sie über `RunError.WithoutValues`. Fertige Sätze der Engine liegen in `args.byLanguage` je Sprache bei; `Texts` und `ui/i18n.js` nehmen den passenden.
- **Reihenfolge** gilt je Automatik, `automation.runs.parallel` begrenzt die Verarbeitung je Knoten.
- **Ziele** (Ordner, Mailserver, TCP-Adresse und Ports, Datenverbindungen mit Schreibrecht, Webhooks) trägt der Verwalter ein. `ServerFolders` löst jeden Pfad auf und lehnt alles ab, was die eingetragene Wurzel verlässt, auch über Verknüpfungen. Dasselbe gilt für die Ordner darin (`done`, `failed`, `.setzerei`). Was ein fremder Server antwortet, steht nur im Protokoll.
- **HTTP-Eingänge** prüfen ihren Schlüssel (`sta_…`) selbst; nach einem Wechsel gilt der vorherige auf Wunsch noch eine Weile (`old_key_until`); im Endpunkt steht dafür `EndpointExceptionKind.OwnKey`.
- **Nach dem Zurückspielen** einer Sicherung sind alle Automatiken angehalten.

### Abgleich und Übernahme

```
Quelle: PartnerService (Schlüssel sts_…) → FeedService: hello, manifest, content/<sha256>   nur lesen
Ziel:   FeedClient → SyncPlanner (Vorschau) → Entscheidungen → SyncRunner (je Eintrag eine Transaktion) → Bericht
Bestand: ImportStage (hochladen oder Ordner lesen) → ImportCheck → ImportRunner → Bericht
```

- **Nur das Ziel handelt.** Die Quelle antwortet auf Fragen mit dem Schlüssel des Partners und kennt das Ziel sonst nicht. Sie zeigt nur veröffentlichte Fassungen aus den Ordnern, die der Schlüssel nennt.
- **Verbindung:** `https` mit geprüftem Zertifikat; ein selbst ausgestelltes gilt erst, wenn ein Verwalter seinen Fingerabdruck verglichen und eingetragen hat. `http` nur zum eigenen Rechner. Keine Weiterleitung, Grenzen für Größe und Zeit.
- **Vorschau und Lauf sind getrennt.** Die Vorschau ändert nichts. Beim Übernehmen prüft jeder Eintrag noch einmal, ob sich hier seither etwas geändert hat. Das Verzeichnis der Quelle wird bei jedem Beginn und Fortsetzen neu gelesen, bei langen Läufen alle paar Minuten; was sie nicht mehr oder anders anbietet, wird nicht übernommen, auch wenn der Inhalt hier schon liegt. Was eine Entscheidung braucht, bleibt liegen, auch bei Läufen nach Zeitplan.
- **Wiederaufsetzbar:** Der Plan steht in der Datenbank, jeder Eintrag ist eine eigene Transaktion mit geprüfter Lease (`exchange.source:<Kennung>`, `exchange.import:<Kennung>`). Fortsetzen holt nur, was fehlt. Jeder Inhalt wird gegen seine Prüfsumme geprüft und geht durch `ContentIntake` und damit durch `TemplateGuard`, wie beim Hochladen.
- **Gelöschtes an der Quelle** wird gemeldet, nie gelöscht. Eine **zurückgenommene Freigabe** nennt die Quelle eigens, mit Grund und Zeit: Das Ziel warnt und fragt, ob die Datei hier stillgelegt wird. Das und eine **ältere Fassung** als die zuletzt geholte entscheidet immer ein Mensch, nie ein Zeitplan.
- **Herkunft** (`exchange_origins`) steht je Fassung: Server, Nummer dort, Verfasser, wer dort freigegeben hat. Fremde Namen sind Text, keine Konten dieses Servers. Dazu kommt die ganze Kette der Server, über die eine Fassung kam (`via`, höchstens 64); sie verhindert, dass eine Datei über einen Umweg zurückkommt. Dafür hat jeder Server genau eine Kennung (`exchange_instance`, eine Zeile, nie zwischengespeichert), die eine Kopie des Datenordners erneuern muss. Was ein Archiv über seine Herkunft sagt, ist ungeprüft und wird so gezeigt, mit der Person, die es übernommen hat.
- **Anwendungen und Automatiken** kommen als Entwurf und abgeschaltet, Verbindungen ohne Kennwörter. Drucker und Verbindungen der Quelle ordnet das Ziel eigenen zu (`exchange_maps`); solange etwas fehlt, wartet der Eintrag. Gegenstand und Vermerk entstehen in derselben Transaktion (Parameter `also` der Dienste).
- **Übernahme:** Pfade vom Arbeitsplatz stellt `StockPaths` auf Pfade der Ablage um und nennt jede Änderung im Bericht. Übernommenes ist nie von selbst freigegeben, neue Drucker sind abgeschaltet. Gelesen wird nur, was Plakette selbst liest. Ordner auf dem Server nur unter den eingetragenen Wurzeln (`ServerFolders`). Eine Übernahme gehört, wer sie begonnen hat; für alle anderen gibt es sie nicht, auch nicht in Meldungen. Was im Verzeichnis eines Archivs steht, ist immer eine Datei, gleich wie sie heißt; Ausgelassenes nennt der Bericht.

- **Drucker am Computer** sind Drucker wie alle anderen: Zuordnung, Web-Anwendungen, Automatiken und Berichte kennen keinen Unterschied. Computer, Standorte, Gerätezugänge und Netzlaufwerk-Hilfsdateien gehören zu ihrem Server und werden nie abgeglichen.

Schnittstelle: `docs/api-exchange.md`.

## 10. Oberfläche

- `wwwroot/ui/`: `app.js` (Start, Hash-Router `#/bereich/…`), `shell.js` und `palette.js` (Rahmen, Suche), `session.js` (Anmeldung), `api.js`, `live.js` (Live-Ereignisse), `i18n.js`, `store.js` (angemeldete Person, Rechte), `registry.js` (Kacheln, Einstellungen, Suche, Befehle der Module), `util.js` (reine Hilfen), `kit.js` als Sammelstelle für `kit/*.js` (Bausteine, siehe `KIT.md`), `pages/<modul>*.js`.
- Eine Seite: `export default { id, route, nav: { section, label, icon, order, permission, when? }, permission?, parent?, narrow?, bare?, render(el, ctx) }` oder eine Liste davon, angemeldet in `ui/pages.js`. Wege sind in allen Sprachen deutsch (`#/benutzer/rollen`), damit Verweise für alle gelten.
- Bereiche der Seitenleiste: Übersicht · Vorlagen · Drucken · Drucker · Verlauf · Auswertung · Daten · Automatisierung · Benutzer · Verwaltung. Sichtbar ist nur, wozu Rechte da sind; „Meine Web-Anwendungen“ steht bei allen, die dort drucken dürfen (`nav.when`). Die Freigabe gehört zu den Vorlagen, Web-Anwendungen und Arbeitsplätze zum Drucken. Den Abschnitten der Einstellungen gibt `ORDER` in `pages/operations-settings.js` dieselbe Reihenfolge.
- Druckaufträge haben zwei Seiten: `#/auftraege` steuert, was noch offen ist, `#/verlauf/auftraege` zeigt alles Vergangene. Zustände, Herkunft und Namen von Aufträgen kommen auf allen Seiten aus `pages/printing-common.js`, Zustände von Druckern aus `pages/printers-common.js`; Texte dazu stehen einmal unter `printing.state.*`, `printing.source.*` und `printers.*`.
- Bedieneroberfläche für den Web-Druck unter `#/drucken`, groß, ohne Seitenleiste, für Touch und Scanner. `#/arbeitsplatz` macht einen Browser zum Arbeitsplatz. Die Seite zeigt nur an; was erlaubt ist, prüft `WebAppRuntime` bei jeder Anfrage gegen den veröffentlichten Stand. Ein Scan landet nie still im falschen Feld: Die Seite markiert, wohin der nächste geht, nimmt ihn aus Mengenfeldern zurück und wählt nur genaue Treffer. Was jemand selbst eingegeben hat und was ein Eintrag ausfüllt, trennt `webapps-input.js`.
- Kein `innerHTML` mit Daten, keine Inline-Skripte/-Styles, keine fremden Server. Hell/dunkel, vollständig mit der Tastatur bedienbar, ab 360 px Breite.
- Sprachdateien `wwwroot/i18n/<modul>.<sprache>.json`, flache Schlüssel mit Modul als Präfix, alle fünf Sprachen; `_todo` für unsichere Übersetzungen. Der Server liest dieselben Dateien (Mails, Export) und liefert ihre Modulnamen unter `/i18n/index.json`; ein neues Modul braucht dort keinen Eintrag. Ein Platzhalter darf selbst ein Text sein (`LocalizedText`, `{ key, args }`) oder eine Liste davon; Server und Browser übersetzen ihn zuerst.

## 11. Betrieb

- Konfiguration: `setzerei.json` im Datenordner, Umgebungsvariablen `SETZEREI_…`, Befehlszeile (in dieser Reihenfolge steigend). Datenordner `%ProgramData%\ICT-Baden\Setzerei`, `/var/lib/ictbaden/setzerei`, sonst `--data`.
- Befehle: `setzerei` (Server), `--demo` (Beispieldaten, simulierte Drucker auf 127.0.0.1, eigener Temp-Ordner), `admin reset-password`, `audit verify`, `backup`, `restore` (`--after-pg-restore` nach `pg_restore`), `certificate create` (selbst signiertes HTTPS-Zertifikat), `service install|uninstall`, `--version`.
- `setzerei-agent`: `connect`, `run`, `status`, `printers`, `networks`, `server`, `service install|uninstall`; Datenordner `%ProgramData%\ICT-Baden\Setzerei Agent`, `/var/lib/ictbaden/setzerei-agent`.
- `/health/live`, `/health/ready`, `/metrics` (Prometheus-Text, abschaltbar, nur mit Recht oder von Loopback).
- Pakete: je Plattform eine Programmdatei mit .NET, daneben die Lizenztexte der Setzerei und von Plakette, unter Linux die systemd-Einheit. Fehlersuchdaten stecken in den DLLs, `.pdb`-Dateien werden nicht ausgeliefert. Der Agent ist ein eigenes Paket ohne die Bild- und Datenbankbibliotheken von Plakette; dass nichts fehlt, prüfen `AgentProgramTests` an der fertigen Datei. Container: Ubuntu 24.04, ohne root, schreibgeschütztes Dateisystem möglich.
- Lizenzen: Über Plakette kommt `Svg.Custom` (MS-PL) mit. Das steht nicht auf der Liste erlaubter Lizenzen für neue Bibliotheken und ist als geerbte, unveränderte Ausnahme hingenommen. Die native SQL-Server-Bibliothek (`Microsoft.Data.SqlClient.SNI.runtime`, nicht quelloffen) ist ausgeschlossen; SqlClient benutzt überall seine verwaltete Verbindung.
- Die Größe der Datenbank misst `DatabaseSize` im Hintergrund und hält sie fünf Minuten: `pg_database_size` braucht auf vollen Servern Sekunden. Wer fragt, wartet höchstens eine Sekunde; Systemseite und `/metrics` kommen ohne den Wert aus.
- **Umgebung** (`GeneralSettings.EnvironmentLabel`): Jeder Server, der nicht der Produktion dient, kennzeichnet alles, was ihn verlässt: Oberfläche, Mails, Webhooks (`environment`), den Agenten beim Verbinden und in `status`, Programme über `GET /client/session` und den Abgleich.
- **Sicherung** (`BackupSchedule`, nur SQLite): täglich nach `operations.backup` und auf Knopfdruck, als Aufgabe `operations.backup` in den Ordner `backup`. Aufgeräumt werden nur die selbst angelegten. Herunterladen und löschen kann man Sicherungen über die API nicht, weil sie alle Daten enthalten. Jede Spalte mit einem Geheimnis meldet ihr Modul mit `AddSecretColumn` an, jeden Verweis auf den Inhaltsspeicher mit `AddContentReference`; `RestoreTests` vergleicht beides mit der Datenbank.
- Mehrere Knoten (nur PostgreSQL): keine Zustände im Speicher, die andere Knoten kennen müssen; Aufgaben und Warteschlangen über Leases mit Ablauf.

**Verlauf:** Das Druckmodul meldet jeden Zustandswechsel über `IPrintJobObserver` und in derselben Transaktion einmal je Auftrag Etiketten, Werte, Zusatzangaben und Material über `IPrintJobRecorder`. Der Verlauf hält Kopien, keine Verweise: Er bleibt lesbar, wenn Auftrag, Drucker oder Vorlage gelöscht sind. Auftrag und Verlaufseintrag tragen dieselbe Kennung, haben aber getrennte Fristen (`printing` 365 Tage, Verlauf 730); Seiten rechnen damit, dass es den Auftrag nicht mehr gibt. Meldungen zu einem Auftrag tragen als Quelle den Bereich, der gedruckt hat (`webapps`, `automation`, sonst `printing`), und der Verlauf führt über `Origin` zu ihm zurück. Ein byteidentischer Nachdruck übernimmt Etiketten und Zusatzangaben mit `IPrintJobRecorder.CopyAsync`. Werte liegen in einer eigenen Tabelle und haben eine eigene Frist. Betriebsereignisse schreibt jedes Modul über `IEventLog` in seiner Transaktion; ein Zustand (`ConditionKey`) öffnet und erledigt sich selbst. Tageszahlen entstehen beim Zustandswechsel und werden beim Korrigieren (z. B. `unclear` → `printed`) nachgeführt; Auswertungen lesen nur sie. Wer Namen nicht sehen darf, bekommt sie auch über Filter, Suche, Sortierung und Export nicht heraus.

**Versand:** `IMailQueue.EnqueueAsync` und Alarme reihen nur ein. Aufgelöst (Gruppen, Rollen, Sprache des Empfängers) und verschickt wird außerhalb der Transaktion von genau einem Knoten; ein gescheiterter Versand bricht nie den Vorgang ab, der ihn ausgelöst hat, und ist selbst nie ein Betriebsereignis. Webhooks gehen nur an eingetragene Ziele, sind mit HMAC-SHA256 signiert, folgen keiner Weiterleitung und enthalten keine Personennamen.

## 12. Tests

- Core-Tests laufen gegen SQLite; mit `SETZEREI_TEST_POSTGRES` dieselben Tests zusätzlich gegen PostgreSQL (`[DbTheory]`). In der CI immer beides.
- HTTP-Tests über `TestServer` mit echter Datenbank (`SetzereiFixture`), je Endpunkt mindestens: ohne Anmeldung, ohne Recht, Erfolg, veraltete Fassung.
- `UpgradeTests` heben eine Datenbank eines früheren Stands (`tests/Setzerei.Tests/Data/stand-1.db.gz`, Beispieldaten) mit den heutigen Migrationen auf beiden Datenbanken an und vergleichen vorher mit nachher.
- Druck nur gegen `PrinterSimulator` auf `127.0.0.1`. **Nie echte Drucker oder Netzwerkgeräte.**
- Beispieldaten (`IDemoSeeder`) entstehen über die Dienste der Module, für Vergangenes mit gestellter Uhr, nie durch direktes Schreiben fremder Tabellen.
- Browsertests (`tests/e2e`) starten den gebauten Server auf `127.0.0.1` und decken Einrichtung, Anmeldung, Benutzer und Rollen, Wirkung von Rechten, Sprachwechsel und die Verwaltung ab; ein Durchgang öffnet jede Seite in jeder Sprache. `chain.test.mjs` geht auf einem frisch eingerichteten Server den ganzen Weg: Vorlage, Drucker, Druck, Warteschlange, Verlauf, Nachdruck, Auswertung, Druck-API, Datenverbindung, Zähler unter Last und harter Neustart mitten in der Übertragung. `chain-approval.test.mjs` geht denselben Weg mit Freigabe durch eine zweite Person, Web-Anwendung und Automatik bis zur Rücknahme. `saving.test.mjs` tippt auf jeder Seite, während das Speichern noch läuft. Es laufen nur so viele Testdateien zugleich, wie Kerne dafür da sind. Dieselbe Kette prüft `ChainTests` in den xUnit-Tests auf beiden Datenbanken, ohne Attrappen. Ohne Browser überspringen sie sich, in der CI sind sie Pflicht. `playwright-core` ist nur Testwerkzeug und wird nicht ausgeliefert.
- CI: bei Push und Pull Request alle Tests unter Linux; bei Tags und von Hand dazu Windows-Tests, Pakete und Container für beide Architekturen. Ein Tag veröffentlicht den Release mit Prüfsummen, Stückliste (SBOM) und Herkunftsnachweis, sobald alles grün ist. Actions sind auf einen Commit festgelegt, Schreibrechte haben nur die Jobs, die etwas ablegen.
- `--screenshots <ordner>` gibt es nicht im Produkt; `tools/screenshots` startet die Demo und fotografiert mit einem Headless-Browser.
