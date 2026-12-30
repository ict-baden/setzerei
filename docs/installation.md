# Installation and configuration

Contents: [Packages](#packages) · [Requirements](#requirements) · [First start](#first-start) · [First label](#first-label) · [Service](#service) · [Container](#container) · [Data folder](#data-folder) · [Configuration](#configuration) · [HTTPS](#https) · [Host names](#host-names) · [PostgreSQL](#postgresql) · [Monitoring](#monitoring) · [Updates](#updates) · [Forgotten password](#forgotten-password)

## Packages

Every [release](https://github.com/ict-baden/setzerei/releases/latest) contains:

| File | |
|---|---|
| `setzerei-win-x64.zip` | Server for Windows |
| `setzerei-linux-x64.tar.gz`, `setzerei-linux-arm64.tar.gz` | Server for Linux |
| `ghcr.io/ict-baden/setzerei` | Server as a [container](#container), for amd64 and arm64 |
| `setzerei-agent-win-x64.zip`, `setzerei-agent-linux-x64.tar.gz`, `setzerei-agent-linux-arm64.tar.gz` | [Agent](agent.md) for printers at other computers |
| `SHA256SUMS.txt`, `setzerei-sbom.cdx.json` | Checksums, and a list of all parts (CycloneDX) |

The address `https://github.com/ict-baden/setzerei/releases/latest/download/<file>` always leads to the current version.

To check a download, compare its checksum (`sha256sum -c --ignore-missing SHA256SUMS.txt`, in PowerShell `Get-FileHash`). The [GitHub CLI](https://cli.github.com/) proves in addition that the file was built from this source:

```bash
gh attestation verify setzerei-linux-x64.tar.gz -R ict-baden/setzerei
```

The Windows files are not code-signed. If Windows shows *Windows protected your PC*, check the file first, then choose *More info* › *Run anyway*.

## Requirements

| System | |
|---|---|
| Windows | x64, Windows Server 2019 or Windows 10 (1809) or newer |
| Linux | x64 or arm64 with glibc 2.38 or newer: Ubuntu 24.04, Debian 13. The packages `libfontconfig1`, `libicu` and `ca-certificates` have to be installed. |
| Container | see [below](#container) |

The packages contain .NET. A package consists of one program file, the licence texts and, for Linux, a systemd unit.

## First start

Unpack the package into the folder where it is going to stay, for example `C:\Program Files\Setzerei` or `/opt/ictbaden/setzerei`, and start the program there (on Linux `./setzerei`):

```bash
setzerei
```

To look around first, `setzerei --demo` starts with made-up data and simulated printers and leaves nothing behind.

The server listens on `http://127.0.0.1:9320` and shows the setup assistant. The assistant asks for the setup code, which is printed on the console, written to the log and stored in `einrichtungscode.txt` in the data folder. The file disappears after setup.

The assistant creates the first administrator. Without the assistant: `setup.adminUser` together with `setup.adminPasswordFile`, see [Configuration](#configuration).

## First label

The overview shows these steps to administrators under *First steps* and ticks them off.

1. **Add a printer** (*Printers → Add printers*). Enter name and address by hand, or approve a network and let the server search it. The page suggests the network the server is in; nothing is searched before you start it.
2. **Print a test label.** The page of the printer offers it, right after adding and any time later. It shows the name, the printer language, the resolution and a frame along the edge, so you see at once whether connection, language and position are right. No template is needed.
3. **Upload a template** (*Templates → Library*). Templates are designed with [Plakette](https://github.com/ict-baden/plakette), the label program that belongs to Setzerei. To try things out, *Add example* puts a small template with two fields and a barcode into the library.
4. **Print it** (*Print labels*). Choose the template, fill in the fields, check the preview and print.

Then create [users with roles](sign-in.md) and set up the [daily backup](backup.md). An account without a role sees nothing and prints nothing.

## Service

As Administrator or root, from the folder where the program is going to stay:

```bash
setzerei service install
```

On Windows the service runs under its own account `NT SERVICE\Setzerei`, on Linux under a dynamic systemd user. With a data folder of your own on Linux, name the account that owns it: `setzerei service install --data /srv/setzerei --user printing`. `service uninstall` removes the service and keeps the data.

If you prefer to install the files yourself on Linux, use the unit from the package. It is the same definition for the fixed folder `/opt/ictbaden/setzerei`. Use either this unit or `service install`, not both.

If the service does not start, the reason is in the event viewer on Windows (*Windows Logs › Application*, source `Setzerei`), on Linux in `journalctl -u setzerei` or `journalctl -u ictbaden-setzerei`.

```bash
sudo mkdir -p /opt/ictbaden
sudo tar -xzf setzerei-linux-x64.tar.gz -C /opt/ictbaden
sudo cp /opt/ictbaden/setzerei/ictbaden-setzerei.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now ictbaden-setzerei
sudo journalctl -u ictbaden-setzerei        # shows the setup code
```

Settings such as addresses go into `setzerei.json` in the data folder, or into the unit with `systemctl edit ictbaden-setzerei`:

```ini
[Service]
Environment=SETZEREI_URLS=https://*:9443
```

Printers at other sites or at the USB port of another computer need the Setzerei Agent there, see [agent.md](agent.md).

## Container

The image `ghcr.io/ict-baden/setzerei` is based on Ubuntu 24.04 and exists for amd64 and arm64. The server runs without root (user 1654) and needs no writable file system besides its volume and `/tmp`.

```bash
docker run -d --name setzerei -p 127.0.0.1:9320:9320 -v setzerei:/var/lib/ictbaden/setzerei ghcr.io/ict-baden/setzerei:1.0
docker logs setzerei        # shows the setup code
```

`1.0.1` is one version, `1.0` the newest correction of it, `latest` the newest version. To build it yourself, from the root of the repository with the submodule checked out: `docker build -f packaging/Dockerfile -t setzerei .`

[`packaging/compose.yaml`](../packaging/compose.yaml) is an example with PostgreSQL. It needs only this one file:

```bash
echo "SETZEREI_DB_PASSWORD=$(openssl rand -hex 24)" > packaging/.env
docker compose -f packaging/compose.yaml up -d
```

- The container listens on all its addresses with plain HTTP on port 9320. The examples publish the port on `127.0.0.1` only. For other computers put a [reverse proxy](#https) in front of it or configure a certificate; then also replace the health check of the image.
- The volume contains the master key `schluessel` even if the data is in PostgreSQL. Without it, stored secrets are lost. See [backup.md](backup.md).
- A folder of the host as volume has to belong to user 1654.
- Commands run with `docker exec setzerei ./setzerei admin reset-password anna --generate`.
- Additional fonts, for example for Chinese, can be mounted read-only under `/usr/local/share/fonts`.

## Data folder

| System | Default |
|---|---|
| Windows | `%ProgramData%\ICT-Baden\Setzerei` |
| Linux | `/var/lib/ictbaden/setzerei` |

Another folder: `--data <folder>` or `SETZEREI_DATA`. It contains the SQLite database, the master key (`schluessel`), logs, backups and `setzerei.json`. With SQLite exactly one server may use a folder.

Only the account of the server and administrators may read the folder, because whoever can read it has every secret and whoever can write to it can make himself an administrator. The server therefore checks an existing folder at every start:

- Access for general groups such as *Users* or *Everyone* (Linux: group and others) is removed. The log names them. If they had access before, consider the master key and the passwords as known.
- A folder or database that belongs to somebody else is refused on Windows. If the content is in order, an administrator takes it over with the `icacls` command from the message; `service install` does so itself as long as the folder is empty. On Linux the server starts, but shows a notice.
- An open folder with files that are not from Setzerei is refused, so that no rights are changed there. Use an empty folder.
- Single accounts that somebody entered on purpose keep their access and appear in a notice.

## Configuration

Values come from `setzerei.json` in the data folder, then from environment variables, then from the command line; the later one wins. Unknown entries in the file stop the start, so that typing errors are noticed. Everything that is not needed to start the server is configured in the browser instead.

```json
{
  "urls": ["https://*:9443"],
  "https": { "certificate": "server.pem", "key": "server.key" },
  "database": { "kind": "postgresql", "connectionString": "Host=db;Database=setzerei;Username=setzerei;Password=…" }
}
```

| File | Environment | Default | Meaning |
|---|---|---|---|
| `urls` | `SETZEREI_URLS` | `http://127.0.0.1:9320` | Addresses, several separated by `;` |
| `trustedProxies` | `SETZEREI_TRUSTED_PROXIES` | – | Addresses of the reverse proxies whose `X-Forwarded-…` headers count, see [HTTPS](#https) |
| `proxyHops` | `SETZEREI_PROXY_HOPS` | 1 | Number of trusted proxies a request passes one after the other |
| `allowedHosts` | `SETZEREI_ALLOWED_HOSTS` | – | Further names of this server, see [Host names](#host-names) |
| `metrics` | `SETZEREI_METRICS` | `true` | Offer `/metrics` |
| `maxRequestMegabytes` | `SETZEREI_MAX_REQUEST_MEGABYTES` | 64 | Largest upload |
| `database.kind` | `SETZEREI_DATABASE_KIND` | `sqlite` | `sqlite` or `postgresql` |
| `database.connectionString` | `SETZEREI_DATABASE_CONNECTION_STRING` | – | PostgreSQL connection |
| `https.certificate` | `SETZEREI_HTTPS_CERTIFICATE` | – | PFX or PEM file, relative to the data folder |
| `https.key` | `SETZEREI_HTTPS_KEY` | – | Private key for PEM |
| `https.password` | `SETZEREI_HTTPS_PASSWORD` | – | Password of the certificate or key |
| `https.hsts` | `SETZEREI_HTTPS_HSTS` | `true` | Tell browsers to use only HTTPS for this name from now on |
| `log.level` | `SETZEREI_LOG_LEVEL` | `information` | `trace`, `debug`, `information`, `warning`, `error` |
| `log.file` | `SETZEREI_LOG_FILE` | `true` | Write log files |
| `log.retainDays` | `SETZEREI_LOG_RETAIN_DAYS` | 30 | Days to keep log files |
| `log.maxFileMegabytes` | `SETZEREI_LOG_MAX_FILE_MEGABYTES` | 20 | Size at which a new file begins |
| `log.eventLog` | `SETZEREI_LOG_EVENT_LOG` | `false` | Also write warnings and errors to the Windows event log (*Windows Logs › Application*, source `Setzerei`). The Windows service always does |
| `setup.code` | `SETZEREI_SETUP_CODE` | random | Fixed setup code, at least 12 letters or digits |
| `setup.adminUser` | `SETZEREI_SETUP_ADMIN_USER` | – | Set up without the assistant |
| `setup.adminPassword` | `SETZEREI_SETUP_ADMIN_PASSWORD` | – | Its first password; has to be changed at the first sign-in |
| `setup.adminPasswordFile` | `SETZEREI_SETUP_ADMIN_PASSWORD_FILE` | – | The same from a file (container secrets) |
| `setup.instanceName` | `SETZEREI_SETUP_INSTANCE_NAME` | computer name | Name of the installation |
| – | `SETZEREI_MASTER_KEY` | file `schluessel` | Key for stored secrets, 32 bytes in Base64. Deliberately not possible in the file. |

## HTTPS

As soon as other computers use the server, passwords and print data should travel encrypted.

- **Own certificate:** set `https.certificate` (and `https.key`) and use an `https://` address. A renewed file is picked up while the server runs. If you put the file into the data folder before the first start, close the folder for other accounts first (Linux: `chmod 700`); the server refuses an open folder with foreign files.
- **Self-signed:** `setzerei certificate create --name labels.example.com` writes `zertifikat.pfx` into the data folder. It is used automatically when no other certificate is configured. Browsers show a warning until the certificate is trusted.
- **Reverse proxy:** let the proxy handle HTTPS, enter its address in `trustedProxies` and make it send `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`. For `/api/v1/events` buffering must be off.

Every computer in `trustedProxies` can claim any address for its requests. Enter the single addresses of the proxies, not a network that also contains users: otherwise they can get around the allowed networks of API clients and the limits for wrong passwords. The proxy has to *append* the address of its caller to `X-Forwarded-For` or replace the header (both are common defaults). With several proxies in a row, list all of them and set `proxyHops` to their number.

Over HTTPS the server sends `Strict-Transport-Security` for half a year. Browsers then refuse plain HTTP **for the whole host name, on every port**. If another service with plain HTTP runs under the same name, give Setzerei its own name or set `https.hsts` to `false`.

## Host names

The server only answers requests for names that belong to it. Otherwise a foreign website could point its own name to the address of your server and use it from the browser of a visitor. These names are always accepted: IP addresses, `localhost`, the name of the computer with and without its domain, names in `urls`, and the public address from the settings. Others, for example an alias in the DNS or the service name inside a container network that Prometheus uses, belong in `allowedHosts`:

```json
{ "allowedHosts": ["labels.example.com", "*.plant.example.com", "setzerei"] }
```

Otherwise the answer is 400 with the code SET-1019.

## PostgreSQL

Create an empty database and an account that owns it, then set the connection. The tables are created at the first start. Several servers can share one PostgreSQL database; all of them need the same master key (`SETZEREI_MASTER_KEY`, or a copy of the file `schluessel`). Choose the collation of the database according to the preferred order of names in lists.

The database has to know letters beyond ASCII: names differing only in upper and lower case (“Ärzte”, “ÄRZTE”) are the same name for Setzerei, and the search ignores case. With `LC_CTYPE` `C` from the operating system this fails for umlauts and accents; the server then shows a notice. Create the database with ICU, for example:

```sql
CREATE DATABASE setzerei OWNER setzerei TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'und';
```

## Monitoring

| Address | Answer |
|---|---|
| `/health/live` | 200 as long as the program runs |
| `/health/ready` | 200 if the database answers, otherwise 503 |
| `/metrics` | Prometheus text; from the same computer, or with an API client that has the permission |

**Behind a reverse proxy on the same computer** every request reaches Setzerei from `127.0.0.1`. It recognises requests from outside by the headers `X-Forwarded-For`, `Forwarded` or `Via`. Make sure the proxy sends one of them, as described under [HTTPS](#https), or do not pass `/metrics` on at all; otherwise the figures (numbers of jobs, printers, files and the version of the server, no names or contents) are open to everybody who reaches the proxy. `SETZEREI_METRICS=false` switches them off.

## Connections the server opens

Setzerei connects to printers, databases, mail servers, sign-in services, other Setzerei servers and webhook targets. All addresses are entered by people with the matching right, never by a template or an input. **Addresses in your own network and `127.0.0.1` are allowed**, because printers and business systems are there. So whoever may manage printers or webhooks can make the server open connections to any computer and port it reaches, including services that only listen on the server itself: printers receive print data, webhooks a signed `POST` whose answer is not shown and whose redirects are not followed. Give the rights to manage printers, webhooks, data connections and sources only to people who may do that, and restrict the outgoing connections of the server with a firewall if other sensitive services run beside it.

## If the server breaks down

Some errors end the whole program, for example a template that exhausts its memory for calls. The service or container then starts again. So that the same work does not take it down again and again, Setzerei notes the beginning and the end of work that reads foreign content: imports, syncs, automations, scheduled tasks, checks and previews. What was interrupted twice this way is refused with SET-7022 (automations: SET-6131), and everything else goes on. An import or a sync continues without the file concerned, a scheduled task pauses for six hours. Print jobs in the queue are finished data and are not computed again: a transfer that was interrupted is `unclear` and is never repeated by itself.

The note applies to the version of the server that broke down. After an update the content is tried again. The log names the work that was refused. Please [report](../SECURITY.md) such a case, because one file should never be able to stop the server.

## Updates

Make a [backup](backup.md), stop the server, replace the program and start it again. The database is adapted at the start; a server that is older than its database refuses to start. With several servers, stop all of them first.

**From 1.0.0: set up the service once more.** The corrections of 1.0.1 are in the program and in the definition of the service, which stays as it was when only the program is replaced. This applies to the server and to every [agent](agent.md#updates), also if they seem to run. The data stays. Repeat `--data` and `--user` if you used them the first time.

```bash
setzerei service uninstall
setzerei service install
```

If you copied `ictbaden-setzerei.service` yourself on Linux, copy the one from the new package over it instead, then run `sudo systemctl daemon-reload` and `sudo systemctl restart ictbaden-setzerei`.

If the service does not start after a command such as `sudo setzerei restore` with 1.0.0, files in the data folder belong to root. Any command of 1.0.1 with `sudo`, for example `sudo setzerei backup`, puts that right.

## Forgotten password

```bash
setzerei admin reset-password anna --generate
```

This also lifts a lock and works while the server runs. `--make-administrator` gives the account the administrator role.
