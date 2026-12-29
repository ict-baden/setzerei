<p align="center">
  <img src="docs/assets/banner.png" alt="Setzerei – the label print server for Plakette: templates with versions and approval, printers and queues, printing in the browser and through an API, automation and history." width="100%">
</p>

<p align="center">
  <a href="https://github.com/ict-baden/setzerei/releases/latest"><img alt="Download: current version" src="https://img.shields.io/github/v/release/ict-baden/setzerei?label=Download&logo=github&logoColor=white&color=2ea44f"></a>
  <img alt="Windows x64" src="https://img.shields.io/badge/Windows-x64-0078D4">
  <img alt="Linux x64 and arm64" src="https://img.shields.io/badge/Linux-x64%20%7C%20arm64-E95420?logo=linux&logoColor=white">
  <a href="docs/installation.md#container"><img alt="Container: ghcr.io/ict-baden/setzerei" src="https://img.shields.io/badge/Container-ghcr.io-2496ED?logo=docker&logoColor=white"></a>
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white">
  <img alt="User interface in English, German, Spanish, French and Chinese" src="https://img.shields.io/badge/UI-en%20%7C%20de%20%7C%20es%20%7C%20fr%20%7C%20zh--Hans-6B7280">
  <a href="LICENSE"><img alt="Licence: MIT" src="https://img.shields.io/badge/Licence-MIT-blue"></a>
  <a href="https://github.com/ict-baden/setzerei/actions/workflows/build.yml"><img alt="Build" src="https://github.com/ict-baden/setzerei/actions/workflows/build.yml/badge.svg"></a>
</p>

<p align="center">
  <b><a href="https://github.com/ict-baden/setzerei/releases/latest">Download</a></b>
  &nbsp;·&nbsp; <a href="#what-setzerei-does">Features</a>
  &nbsp;·&nbsp; <a href="#setzerei-and-plakette">With Plakette</a>
  &nbsp;·&nbsp; <a href="#quick-start">Quick start</a>
  &nbsp;·&nbsp; <a href="#print-from-your-own-program">Print API</a>
  &nbsp;·&nbsp; <a href="#documentation">Documentation</a>
  &nbsp;·&nbsp; <a href="#limits-honestly">Limits</a>
</p>

<br>

<p align="center">
  <b>One place for all labels of a company, and one server that prints them.</b><br>
  Setzerei keeps the templates with versions and approval, knows the printers, and prints from the browser, from other programs and by itself.<br>
  It runs on your own server, on Windows, Linux or in a container. No cloud, no editions, no licence key.
</p>

<p align="center">
  <sub>library with versions and check-out &nbsp;·&nbsp; approval with signatures &nbsp;·&nbsp; print queues &nbsp;·&nbsp; web apps for operators &nbsp;·&nbsp; print API with PNG and PDF &nbsp;·&nbsp; automations &nbsp;·&nbsp; history and reports &nbsp;·&nbsp; Active Directory, Entra ID, OpenID Connect</sub>
</p>

> [!NOTE]
> **Deutsch:** Setzerei ist der Label-Print-Server zu [Plakette](https://github.com/ict-baden/plakette): zentrale Vorlagenablage mit Versionen und Freigabe, Drucker und Warteschlangen, Drucken im Browser, Web-Anwendungen für Bediener, Druck-API, Automatiken, Verlauf und Auswertung. Läuft auf dem eigenen Server unter Windows, Linux oder im Container, mit SQLite oder PostgreSQL. Download unter [Releases](https://github.com/ict-baden/setzerei/releases/latest), zum Ausprobieren `setzerei --demo`. Die Oberfläche gibt es auf Deutsch, Englisch, Spanisch, Französisch und Chinesisch; diese Doku ist Englisch. [Demovideo auf Deutsch](docs/assets/setzerei-demo-de.mp4).

<p align="center">
  <a href="docs/assets/setzerei-demo-en.mp4"><img src="docs/assets/demo-preview.webp" alt="Short preview of the demo video: Setzerei in the browser, from the template to the printed label" width="800"></a><br>
  <sub><a href="docs/assets/setzerei-demo-en.mp4"><b>Watch the demo video</b></a> &nbsp;·&nbsp; <a href="docs/assets/setzerei-demo-de.mp4">auf Deutsch</a></sub>
</p>

## What Setzerei does

<table>
  <tr>
    <td width="33%" align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/overview-dark.png">
        <img alt="Overview: labels printed today, errors, printers that are down and waiting jobs as tiles, a chart of the last 14 days and the latest jobs." src="docs/assets/screenshots/overview-light.png" width="290">
      </picture>
    </td>
    <td width="33%" align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/library-dark.png">
        <img alt="Template library: folder tree on the left, tiles showing each label, some of them waiting for approval." src="docs/assets/screenshots/library-light.png" width="290">
      </picture>
    </td>
    <td width="33%" align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/compare-dark.png">
        <img alt="Two versions of a shipping label side by side, with the list of changes below." src="docs/assets/screenshots/compare-light.png" width="290">
      </picture>
    </td>
  </tr>
  <tr>
    <td valign="top"><b>Overview</b><br>
      What was printed today, which printer needs help, what is waiting for a decision. Live, for everybody who runs the printers.</td>
    <td valign="top"><b>Library</b><br>
      Templates, images and tables in folders with rights. Every save is a version with a comment, files are checked out and in, old versions come back with a click.</td>
    <td valign="top"><b>Compare</b><br>
      Two versions side by side: as an image and as a list of changes in words. You see what a change does before it is printed.</td>
  </tr>
  <tr>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/print-dark.png">
        <img alt="Print page with values filled in, printer, quantity and a live preview of the label." src="docs/assets/screenshots/print-light.png" width="290">
      </picture>
    </td>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/queues-dark.png">
        <img alt="Queues of all printers with waiting, held and unclear jobs." src="docs/assets/screenshots/queues-light.png" width="290">
      </picture>
    </td>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/printers-dark.png">
        <img alt="All printers with their state, group and location." src="docs/assets/screenshots/printers-light.png" width="290">
      </picture>
    </td>
  </tr>
  <tr>
    <td valign="top"><b>Print in the browser</b><br>
      Fill in the fields, check the preview, print. Printers with fitting media come first, and wrong values are named before anything is sent.</td>
    <td valign="top"><b>Queues</b><br>
      One queue per printer: hold, resume, move, reorder, redirect. If a transfer breaks, Setzerei asks instead of printing twice.</td>
    <td valign="top"><b>Printers</b><br>
      Network, TLS, LPR and CUPS, pools and profiles, state and search in the network. A small <a href="docs/agent.md">agent</a> reaches USB and Windows printers and other sites.</td>
  </tr>
  <tr>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/approval-dark.png">
        <img alt="A nameplate waiting for approval, with comment, preview and the buttons Approve and Return for changes." src="docs/assets/screenshots/approval-light.png" width="290">
      </picture>
    </td>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/webapp-dark.png">
        <img alt="Web app “Today's parcels”: tick deliveries, choose a printer, print." src="docs/assets/screenshots/webapp-light.png" width="290">
      </picture>
    </td>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/automation-dark.png">
        <img alt="Automation with an HTTP input: the address for other programs, the key and a preview of the sample." src="docs/assets/screenshots/automation-light.png" width="290">
      </picture>
    </td>
  </tr>
  <tr>
    <td valign="top"><b>Approval</b><br>
      Workflows with steps, four-eyes rule, signatures and planned release. Where a workflow applies, only the approved version is printed, on every way.</td>
    <td valign="top"><b>Web apps</b><br>
      Print pages for operators, put together without code: fields, lookups in databases, scanning. For shared stations with short code or badge.</td>
    <td valign="top"><b>Automations</b><br>
      Print without pressing a button: from folders, HTTP, TCP, database tables, schedules and mailboxes, with a reply to the other system.</td>
  </tr>
</table>

<table>
  <tr>
    <td width="33%" align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/history-dark.png">
        <img alt="A printed job with the image of the label, the printed values, the printer and each step with its time." src="docs/assets/screenshots/history-light.png" width="290">
      </picture>
    </td>
    <td valign="middle"><b>History and reports</b><br>
      Who printed what, when, where and with which values, with search, reprint and an audit log whose chain can be verified. Reports by template, printer, person or site, alerts by mail or webhook. How long values and names are kept is up to you.</td>
  </tr>
</table>

### And also

<table>
  <tr>
    <td width="50%" valign="top"><b>Shared numbers and data</b><br>Counters in the database that never give a number twice, connections to SQL Server, PostgreSQL, MySQL, ODBC, SQLite, CSV and Excel, and replacement tables. <a href="docs/data-connections.md">Data →</a></td>
    <td width="50%" valign="top"><b>Sign-in and rights</b><br>Active Directory, LDAP, Microsoft Entra ID and OpenID Connect, roles with rights per folder and printer group, keys for programs. <a href="docs/sign-in.md">Sign-in →</a></td>
  </tr>
  <tr>
    <td valign="top"><b>Test and production</b><br>Servers for development and test are marked in colour, and approved templates are synchronised to the next one with a preview. <a href="docs/environments.md">Environments →</a></td>
    <td valign="top"><b>Network drive</b><br>The library as a drive on Windows, macOS and Linux: every save becomes a version, a locked file is checked out. <a href="docs/network-drive.md">Network drive →</a></td>
  </tr>
  <tr>
    <td valign="top"><b>Made for operation</b><br>SQLite for one server, PostgreSQL for several. Daily backup, health checks, Prometheus metrics, HTTPS, Windows service and systemd. <a href="docs/installation.md">Installation →</a></td>
    <td valign="top"><b>Your data stays with you</b><br>No telemetry and no account with us. The server connects only to what you set up: printers, databases, mail server, sign-in service.</td>
  </tr>
</table>

## Setzerei and Plakette

[**Plakette**](https://github.com/ict-baden/plakette) is the label designer for Windows, Linux and macOS. **Setzerei** is the server for it. Plakette designs, Setzerei stores, approves and prints. Both are free and open source, and each works without the other: Plakette prints on its own, and Setzerei prints for people who never open a designer.

| | |
|---|---|
| **The same core** | Setzerei draws and prints with the core of Plakette 1.8.1. The same template with the same values gives the same printer data, byte for byte; automatic tests compare both. |
| **From Plakette to the server** | Connect Plakette with the address of the server and sign in once in the browser. The library then opens in Plakette: check out, change, check in, submit for approval, and print on the printers of the server. |
| **From the server to Plakette** | *Open in Plakette* on the page of a template starts Plakette with this template. |
| **Bring what you have** | Existing `.plakette` files, printers and shared variables of Plakette are imported with a check and a report. |

You need Plakette **1.8.0 or later** for the connection: [download Plakette](https://github.com/ict-baden/plakette/releases/latest) · [how to connect it](https://github.com/ict-baden/plakette/blob/main/docs/server.md). Older versions, and other programs, can use the [network drive](docs/network-drive.md).

## Quick start

**Look around first.** The demo comes with made-up data and simulated printers. It keeps everything in a temporary folder and deletes it at the end. The sample templates and values are in German, also when the interface is in another language.

```bash
setzerei --demo
```

Open `http://127.0.0.1:9320`; the console shows the accounts and the password.

**Install it.**

| System | Download |
|---|---|
| Windows x64 | [setzerei-win-x64.zip](https://github.com/ict-baden/setzerei/releases/latest/download/setzerei-win-x64.zip) |
| Linux x64 | [setzerei-linux-x64.tar.gz](https://github.com/ict-baden/setzerei/releases/latest/download/setzerei-linux-x64.tar.gz) |
| Linux arm64 | [setzerei-linux-arm64.tar.gz](https://github.com/ict-baden/setzerei/releases/latest/download/setzerei-linux-arm64.tar.gz) |
| Container | `ghcr.io/ict-baden/setzerei` |

The packages contain .NET. Unpack one and start `setzerei`: a setup assistant in the browser creates the first administrator. `setzerei service install` makes it a Windows service or a systemd service.

**Or with Docker:**

```bash
docker run -d --name setzerei -p 127.0.0.1:9320:9320 -v setzerei:/var/lib/ictbaden/setzerei ghcr.io/ict-baden/setzerei
docker logs setzerei        # shows the setup code
```

From the empty server to the first printed label in four steps: [First label](docs/installation.md#first-label).

## Print from your own program

Data in, label out. Create a key under *Users → API access*, then:

```bash
# print two labels
curl "https://labels.example.com/api/v1/print/jobs" \
  -H "Authorization: Bearer $SETZEREI_KEY" -H "Content-Type: application/json" -H "Idempotency-Key: delivery-4711-1" \
  -d '{ "template": "Versand/Paketaufkleber", "printer": "Versand 1", "quantity": 2, "values": { "Sendung": "340012345678" } }'

# or fetch the label as an image, without a printer
curl "https://labels.example.com/api/v1/print/png" -o label.png \
  -H "Authorization: Bearer $SETZEREI_KEY" -H "Content-Type: application/json" \
  -d '{ "template": "Versand/Paketaufkleber", "values": { "Sendung": "340012345678" } }'
```

`/print/pdf` takes the same body and answers with a PDF. The `Idempotency-Key` makes sure that a repeated request does not print twice. Programs that already print through the API of Plakette can keep their format. Everything else, with examples for PowerShell and C#: [Print API](docs/print-api.md).

## Documentation

| Set up and run | For programs |
|---|---|
| [Installation and configuration](docs/installation.md) | [Print API](docs/print-api.md) |
| [Printers at other sites and computers](docs/agent.md) | [API foundation](docs/api-foundation.md) · [error codes](docs/error-codes.md) |
| [Sign-in](docs/sign-in.md) | API: [library](docs/api-library.md) · [approval](docs/api-approval.md) · [printers](docs/api-printers.md) |
| [Backup and restore](docs/backup.md) | API: [variables and data](docs/api-data.md) · [history and reports](docs/api-history.md) |
| [Variables and data connections](docs/data-connections.md) | API: [web apps](docs/api-webapps.md) · [sync and import](docs/api-exchange.md) |
| [Automations](docs/automation.md) | [Setzerei.Client for .NET](docs/client.md) |
| [Environments, sync and import](docs/environments.md) | [Development](docs/development.md) |
| [Network drive](docs/network-drive.md) | [Architecture](ARCHITEKTUR.md) (German) |
| [Data and privacy](docs/data-and-privacy.md) | [Changelog](CHANGELOG.md) |

A running server describes its API at `/api/v1/openapi.json`.

## Limits, honestly

- Most label printers do not confirm single labels. “Sent” therefore means that the printer took all data; “printed” is only shown if the printer reported it.
- The server prints on network printers and CUPS queues. Printers at the USB port of a computer, or known only to Windows, need the [agent](docs/agent.md) there.
- There is no second factor of its own; use one through your sign-in service.
- Spanish, French and Chinese are translations that native speakers have not reviewed yet.

The complete list, with what was tested how: [Limitations](docs/limitations.md).

## Build it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone --recurse-submodules https://github.com/ict-baden/setzerei
cd setzerei
dotnet run --project src/Setzerei -- --demo
```

More in [Development](docs/development.md) and [CONTRIBUTING.md](CONTRIBUTING.md).

## Publisher

Setzerei is published by **ICT Baden GmbH** – free and open source software under the [MIT licence](LICENSE).

| | |
|---|---|
| Legal notice (Impressum) | [ict-baden.de/impressum](https://ict-baden.de/impressum/) |
| Data and privacy | [what the server stores and where it connects](docs/data-and-privacy.md) |
| Support | free via GitHub, guaranteed with a [support contract](SUPPORT.md) |
| Security | [SECURITY.md](SECURITY.md) |
| Third-party licences | [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) |

<sub>ZPL, EPL, CPCL, TSPL, DPL, SBPL and the names of manufacturers and products are trademarks of their owners; they are used only to describe compatibility. Setzerei is an independent program and is not affiliated with any printer manufacturer.</sub>

<br>

<p align="center">
  <img src="docs/assets/logo.svg" alt="" width="48"><br>
  <sub><b>Setzerei</b> · The label print server · published by ICT Baden GmbH</sub>
</p>
