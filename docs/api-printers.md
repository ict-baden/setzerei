# Printers API

Printers, printer groups, print profiles, search and import. The conventions of [api-foundation.md](api-foundation.md) apply: lists, versions, bulk actions, errors.

## 1. Rights

Every printer belongs to at most one printer group. Roles give rights per group; a group inherits those of its parent. Printers without a group follow the default of the role. What somebody may not see answers 404 and is missing from lists and numbers.

| Right on the group | Allows |
|---|---|
| `see` | list, state, history, ask the device for its state |
| `print` | use for printing |
| `jobs` | manage the jobs of others |
| `control` | hold, resume, redirect (on both printers), block for automation |
| `manage` | change location, description, tags, print settings, loaded media, in service |

| Permission | Additionally needed for |
|---|---|
| `printers.manage` | adding, importing and deleting printers, and changing name, connection, address, certificate, language, device profile, resolution, print heads, fonts, manufacturer, model and pool mode |
| `printers.manageGroups` | creating, changing and deleting groups, moving a printer to another group |
| `printers.manageProfiles` | creating, changing and deleting print profiles |
| `printers.discover` | searching a network |
| `printers.computers` | connecting, changing, blocking and deleting computers with an agent, maintaining sites |

A permission never replaces the right on the group; both are needed.

## 2. Printers

- `GET /printers?group=<id>|none` – `group` includes the subgroups. Fields: `name`, `description`, `location`, `address`, `manufacturer`, `model`, `groupName`, `health`, `connection`, `language`, `groupId`, `settingsSource`, `printProfileId`, `dpi`, `enabled`, `held`, `redirected`, `blockedForAutomation`, `tag`, `createdAt`, `checkedAt`. `sort=attention` puts faults first and printers out of service last. Item:

```json
{ "id", "name": "Versand Tor 3", "description": null, "location": "Halle 1, Tor 3", "group": { "id", "name" }|null,
  "connection": "network", "address": "192.0.2.10:9100", "language": "zpl", "deviceProfile": "…"|null, "manufacturer": null, "model": "Thermo 4", "dpi": 203,
  "enabled": true, "held": false, "redirected": false, "redirectTo": { "id", "name" }|null, "blockedForAutomation": false, "tags": ["Versand"], "memberCount": 0,
  "settingsSource": "label"|"own"|"profile",
  "status": { "health": "error", "reasons": ["printers.reason.headOpen"], "checkedAt": "…", "since": "…", "detail": null, "origin": "poll"|"manual"|"sender"|"members" },
  "rights": ["see", "print", "jobs", "control", "manage"], "createdAt", "version": 3 }
```

- `GET /printers/{id}` → plus `certificateSha256`, `heads`, `headWidthMm`, `fonts`, `controlReason`, `controlledBy`, `controlledAt`, `groupMode`, `members`, `memberOf`, `redirectedFrom`, `settings`, `printProfile`, `effectiveSettings` (what applies when printing), `loadedMedia`, `reportsStatus`, `createdBy`, `updatedAt`, `updatedBy`.
- `POST /printers` `{ "name", "connection": "network", "address", "language", "deviceProfile"?, "dpi", "groupId"?, … }` → 201. `PATCH /printers/{id}` with the same fields; `settings` and `loadedMedia` replace their whole value. `DELETE /printers/{id}`.
- `GET /printers/summary` → numbers over all visible printers: `{ "total", "ready", "warning", "error", "offline", "unknown", "disabled", "held", "redirected" }`. The states do not count printers out of service.
- `POST /printers/usage` `{ "ids" }` → web apps, stations and automations that use them, see [api-data.md](api-data.md#used-in).
- `GET /printers/tags` → `{ "items": [ { "tag", "count" } ] }`; `GET /printers/options` → languages, device profiles and resolutions in the language of the request.

| `connection` | `address` |
|---|---|
| `network` | `host[:port]`, default port 9100 |
| `tls` | `host[:port]`; `certificateSha256` pins the certificate of the device and is mandatory |
| `lpr` | `host[:port]/queue` |
| `system` | name of a queue of the operating system: CUPS of the server or, with `computerId`, any queue the agent of that computer reports |
| `file` | file name in `<data>/print-files`; not on production servers |
| `group` | none: a pool with `memberIds` in their order and `groupMode` `failover` (the first that can print) or `roundRobin` |

One address belongs to one printer at most (409 SET-3004). All members of a pool have the same language and resolution; the pool takes both from the first one.

`settings`: `darkness` 0–30, `speedIps` 1–14, `printMode`, `media`, `topShiftMm` and `leftShiftMm` −15 to 15, `rotate180`. `null` = value of the label.

## 3. State

`health` is `ready`, `warning` (prints, but needs attention), `error` (cannot print), `offline` (not reachable) or `unknown`. `reasons` are text keys, the most serious one first. A state without a recent report is `unknown`, never `ready`.

- `POST /printers/{id}/check` asks the device now and answers with the printer; 409 `printers.busy` (SET-3020) if the connection does not become free in time.
- `GET /printers/{id}/history` – changes of state, fields `at`, `to`. Item: `{ "id", "at", "from", "to", "reasons", "detail", "origin" }`.
- Event topic `printers`: `{ "type": "printer"|"group"|"profile"|"status", "id", "change" or "health" }`, only for printers the caller may see.

The settings `printers.monitoring` define interval, waiting time, longest interval during an outage and how long the history is kept.

## 4. Control

`POST /printers/{id}/control` `{ "action", "targetId"?, "reason"? }` → printer.

| `action` | Effect |
|---|---|
| `hold`, `resume` | the queue accepts jobs but does not send them; continue |
| `redirect`, `endRedirect` | jobs go to `targetId`, which needs the same language and resolution and must not be redirected itself |
| `blockAutomation`, `allowAutomation` | automations may not use the printer |

`POST /printers/bulk` `{ "action", "ids", … }` → bulk result. Actions: `hold` (`reason`), `resume`, `blockAutomation`, `allowAutomation`, `enable`, `disable`, `move` (`groupId`), `addTags`, `removeTags` (`tags`), `assignProfile` (`printProfileId`, `null` = values of the label), `check`, `delete`.

## 5. Adding printers

- `POST /printers/test` `{ "connection", "address", "certificateSha256"?, "language"?, "deviceProfile"? }` → `{ "reachable", "health", "reasons", "detail", "certificateSha256", "milliseconds" }`. Only the state is queried, nothing is printed. With `tls`, the answer contains the fingerprint the device presents.
- `GET /printers/discover` → networks, ports and queues of the operating system that may be searched. `suggested` names networks the server itself is in and that are not approved yet, for those who may approve them (`printers.manage`); they are not searched. `POST /printers/discover` `{ "network": "192.0.2.0/24" }` → `{ "items": [ { "address", "name", "manufacturer", "model", "suggestion": { "language", "deviceProfile", "confidence" }|null, "known", "existing" } ] }`. Only networks from the setting `printers.discovery` are searched (422 SET-3010), one search at a time (409 SET-3011).
- `GET /printers/import/template?language=de&format=csv|xlsx` – empty table. `GET /printers/export` writes the same columns; pools are left out.
- `POST /printers/import/preview` `{ "text" | "workbook" (XLSX as Base64), "updateExisting", "groupId"? (for new printers without a group of their own) }` → `{ "columns", "ignoredColumns", "knownColumns", "rows": [ { "line", "action": "create"|"update"|"error", "values", "errors": { "<column>": [ { "key", "args" } ] } } ] }`. `knownColumns` are all columns an import can read. Nothing is changed. `POST /printers/import` with the same body and optionally `lines` → `{ "results": [ { "line", "name", "action", "printerId", "error" } ] }`. At most 1000 rows. Headings may be in any language of the interface; empty cells keep the old value when updating. A group is written with its path, `Plant/Hall 1`.

## 6. Printer groups

- `GET /printer-groups` → all visible groups, ordered by path: `{ "id", "name", "parentId", "path": [], "description", "printerCount", "counts", "rights", "createdAt", "updatedAt", "version" }`. `counts` includes subgroups.
- `POST /printer-groups` `{ "name", "parentId"?, "description"? }`, `PATCH /printer-groups/{id}`. Moving a group needs `manage` on the group and on the new parent; on the top level it needs `manage` by default of the role.
- `DELETE /printer-groups/{id}` answers 409 SET-3002 while the group has contents; `?moveContents=true` moves them to the parent group.

## 7. Print profiles

- `GET /printer-profiles` – fields `name`, `language`, `updatedAt`. Item: `{ "id", "name", "description", "language": "zpl"|null, "settings", "printerCount", "updatedAt", "updatedBy", "version" }`. `language` is a hint for people. `GET /printer-profiles/{id}` adds the visible `printers`; `printerCount` counts all.
- `POST`, `PATCH`, `DELETE`. A change applies to all printers that use the profile at once. A used profile cannot be deleted (409 SET-3003).

## 8. Printers at computers

A printer with `computerId` is reached through the [agent](agent.md) of this computer, with the connections `network`, `tls`, `lpr` and `system`. `file` and `group` are not possible there. The same address at two computers means two printers. Setting it needs `printers.manage` and `manage` on the group of the computer.

- Printers in lists carry `viaComputer` (`true` even if the caller may not see the computer), `computer` and `site`, each `{ "id", "name" }|null`. Lists filter by `computerId` and `siteId`; the CSV files have the column `computer`.
- `POST /printers/test` and `POST /printers/discover` take `computerId`, `GET /printers/discover?computerId=…` answers with the queues, networks and ports of that computer. A search there covers only what is allowed at the computer.
- Reasons for a printer that is `offline`: `printers.reason.computerOffline` and others, see the texts `printers.reason.…`.
- `GET /print/queues` carries the same three fields.

## 9. Computers and sites

A computer belongs to at most one printer group and is visible with `see` on it. Setting up its reported queues needs `manage` there. Changes need the permission `printers.computers` and `manage` on the group.

- `GET /computers` – fields `name`, `description`, `state`, `siteId`, `siteName`, `groupId`, `groupName`, `machine`, `system`, `agentVersion`, `seenAt`, `createdAt`. Item:

```json
{ "id", "name": "Packplatz Nord", "description": null, "site": { "id", "name" }|null, "group": { "id", "name" }|null,
  "state": "pending"|"connected"|"disconnected"|"updateRequired"|"blocked", "since": "…", "seenAt": "…",
  "machine": "PACK-NORD-01", "system": "Microsoft Windows 10.0.26100", "address": "192.0.2.10", "agentVersion": "0.9.0",
  "printers": 2, "printersDown": 0, "waitingJobs": 0, "newQueues": 1, "canManage": true, "canAddPrinters": true, "createdAt", "version": 3 }
```

- `GET /computers/{id}` → plus `enrolledAt`, `codeExpiresAt`, `queues`, `hiddenQueues` (number of queues that are not allowed at the computer), `queueProblem`, `networks`, `ports`, `inventoryAt`, `createdBy`, `updatedAt`, `updatedBy`. A queue: `{ "id", "name", "isDefault", "driver", "driverVersion", "port", "model", "firstSeenAt", "printer": { "id", "name" }|null, "known" }`.
- `POST /computers` `{ "name", "description"?, "siteId"?, "groupId"? }` → 201. `PATCH /computers/{id}` with the same fields and `blocked`. `DELETE /computers/{id}` answers 409 SET-3105 while printers are set up there and 409 SET-3110 while it is connected; block it first or stop its agent.
- `POST /computers/{id}/code` `{ "hours": 1 }` (1 to 168) → `{ "code", "expiresAt", "server", "fingerprint" }`. The code has twelve letters in three groups, is shown only here and works once; a new one replaces the previous one. `fingerprint` is set if the certificate of the server is self-signed.
- `POST /computers/{id}/refresh` asks the agent for its queues now.
- `POST /computers/bulk` `{ "action": "block"|"unblock"|"move"|"assignSite"|"delete", "ids", "groupId"?, "siteId"? }` → bulk result.
- `GET /computers/summary` → `{ "total", "connected", "disconnected", "pending", "updateRequired", "blocked" }`.
- `GET /computers/queues` – all reported queues with computer, driver and version, fields `name`, `driver`, `driverVersion`, `port`, `model`, `computer`, `computerId`, `system`, `siteId`, `siteName`, `known`, `firstSeenAt`; `GET /computers/queues/export?format=csv`. `GET /computers/drivers` → `{ "items": [ { "driver", "queues", "versions": [ { "version", "queues", "computers" } ] } ] }`, drivers with mixed versions first.
- `GET /sites`, `GET /sites/{id}`, `POST`, `PATCH`, `DELETE`: `{ "name", "description", "address", "contact" }`, answers add `computers` and `printers` with numbers by state. A site with computers cannot be deleted (409 SET-3106).
- Event topic `computers`: `{ "type": "computer"|"site", "id", "change" }`.

The endpoints below `/agent` are for agents only, see [agent.md](agent.md#protocol).
