# Changelog

All notable changes to Setzerei are documented here. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), versions: [SemVer](https://semver.org/).

## [Unreleased]

## [1.0.1] - 2026-12-30

The service now starts on Windows, Debian and Fedora. Everybody who runs Setzerei 1.0.0 as a service, or tried to, should update. The container is not affected.

### Fixed

- **Windows:** the service of the server ended right after `service install`, without a message, because its account was not allowed into the folders `logs` and `tmp`. The agent ran, but wrote no log.
- **Debian 13, Fedora:** the service of the server crashed at the start, because the system did not let it load a library of its own.
- **Ubuntu 24.04:** with HTTPS configured, the service of the server crashed at the start, because its account had no home directory. For the same reason an agent could not reach a server over HTTPS on some systems.
- **Linux:** after `sudo setzerei restore` or `certificate create` the service could not read the new files and did not start, and after `sudo setzerei backup` it could not write backups of its own. The commands now leave everything in the data folder to the account of the service.
- **Linux:** `--user` now creates the data folder for the named account. An account that does not exist is refused before the code of an agent is used up.
- A message about an unreadable PostgreSQL connection string no longer repeats parts of it.

**After the update from 1.0.0, set up the service of the server and of every agent once more**, also if they run, see [Updates](docs/installation.md#updates). The data stays.

### Added

- On Windows, server and agent write warnings, errors and the reason of a failed start to the event log (*Windows Logs › Application*). The setup code never appears there.
- Every release is now installed and started as a service on Windows, Debian, Ubuntu and Fedora before it is published.

## [1.0.0] - 2026-12-29

Setzerei 1.0. The functions are those of 0.9.0, and an update from 0.9.0 needs no changes to configuration, data or programs that use the API.

- The container image is now also available under the tag `1.0`. If you run the tag `0.9`, change it to `1.0` to receive further corrections.
- The demo videos have background music.

What was tested how is listed in [Limitations](docs/limitations.md).

## [0.9.0] - 2026-12-29

The first public version of Setzerei, the label print server for [Plakette](https://github.com/ict-baden/plakette): one place for all labels of a company, and one server that prints them. It runs on your own server, on Windows, Linux or in a container, with SQLite or PostgreSQL.

### Templates

- **Library** with folders, rights and numbered versions. Files are checked out and in, old versions can be compared as an image and as a list of changes, and restored.
- **Approval** with workflows you can draw yourself: steps, four-eyes rule, signatures, planned release and withdrawal. Where a workflow applies, only the approved version is printed, whatever way is used.
- **Works with Plakette 1.8.0 or later:** open, check out, check in and print templates of the server directly in Plakette, or start it with *Open in Plakette* in the browser. Older versions and other programs use the [network drive](docs/network-drive.md).
- **Search** for texts, barcodes, variables, fonts and sizes of labels, and a report on all templates.

### Printing

- **In the browser** with live preview, checked values and printers whose loaded media fit. Labels can be saved as a PDF as well.
- **Queues** for every printer: hold, resume, move, redirect, pools. If a transfer breaks, a person decides; nothing is printed twice by itself.
- **Printers** over network, TLS, LPR and CUPS, with state, search in the network and test label. The [Setzerei Agent](docs/agent.md) reaches USB and Windows printers and other sites; it connects outwards only.
- **Web apps** for operators, put together without code: fields, lookups in databases, scanning, large controls. Shared stations are used with a short code or badge.
- **Automations** print without pressing a button, from folders, HTTP, TCP, database tables, schedules and mailboxes, and reply to the other system.
- **Shared counters** never give a number twice. [Data connections](docs/data-connections.md) read SQL Server, PostgreSQL, MySQL, ODBC, SQLite, CSV and Excel.

### For your own programs

- [Print API](docs/print-api.md): send values, get printed labels, with a key against double printing, several records per request and waiting for the result. Requests in the form of the Plakette API work unchanged.
- `POST /print/png` and `POST /print/pdf` return the labels as images or as a PDF instead of printing them.
- A complete API with an OpenAPI description for everything the browser can do.

### Records

- **History** of every job with values, person, printer and result; reprint byte for byte or made anew.
- **Reports** by template, printer, person or site with export, and **alerts** by mail or webhook.
- **Audit log** with a chain that shows changed and removed entries. Retention periods for everything, and recording of persons and values can be switched off.

### Operation

- Sign-in with own accounts, Active Directory, LDAP, Microsoft Entra ID or OpenID Connect; roles with rights per folder and printer group.
- Servers for development, test and production, with synchronisation of approved templates between them; import of existing labels, printers and variables from Plakette.
- Daily backup, health checks, Prometheus metrics, HTTPS, Windows service and systemd.
- Templates are treated as hostile input: they cannot reach files, databases or networks nobody has approved.
- Interface in English, German, Spanish, French and Chinese, light and dark. Demo with made-up data and simulated printers: `setzerei --demo`.

What is missing or different than you might expect is listed in [Limitations](docs/limitations.md).

[Unreleased]: https://github.com/ict-baden/setzerei/compare/v1.0.1...HEAD
[1.0.1]: https://github.com/ict-baden/setzerei/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/ict-baden/setzerei/compare/v0.9.0...v1.0.0
[0.9.0]: https://github.com/ict-baden/setzerei/releases/tag/v0.9.0
