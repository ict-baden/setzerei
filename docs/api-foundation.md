# Foundation API

The part of the HTTP API that every page and every module relies on: setup, sign-in, the current user, users, groups, roles, permissions, sessions, API clients, audit log, settings, events, notices, tasks and server information. The user interface uses nothing else. The machine-readable form is generated at `/api/v1/openapi.json`.

## 1. Conventions

Base path `/api/v1`. JSON in UTF-8, field names `camelCase`, times ISO 8601 UTC with milliseconds (`2026-12-23T09:15:00.000Z`), ids opaque strings, missing values `null`. Unknown fields in a request are rejected with 422 (`common.unknownField`), so typing errors do not get lost.

**Browser requests** authenticate with the cookie `setzerei_session` (`HttpOnly`). Every request other than `GET`/`HEAD` additionally needs the header `X-Setzerei: 1` and, if the browser sends `Origin`, one that matches the server; otherwise 403 `common.crossSite`. This also applies to `POST /session` and `POST /setup`.

**API clients** send `Authorization: Bearer <key>` and need neither cookie nor `X-Setzerei`. If the header is present, the cookie is ignored.

**Background polling** sends `X-Setzerei-Background: 1`. Such requests and the event stream do not extend the idle time of the session.

**Errors** always look like this. The user interface translates `key` with `args`; `message` is the same as a sentence in the language of `Accept-Language`, for programs without texts of their own:

```json
{ "error": { "code": "SET-1003", "key": "common.invalid", "args": {}, "message": "Please check the marked entries.",
             "fields": { "password": [ { "key": "security.password.tooShort", "args": { "min": 12 }, "message": "…" } ] },
             "requestId": "0HN…" } }
```

`fields` is only present for 422. Field names use the path in the request (`admin.password`, `folderRights.overrides`, `value.count` for settings). A value of the wrong type is a 400 with the path in `args.name`.

| Status | Code | Key | Meaning |
|---|---|---|---|
| 400 | SET-1001 | `common.badRequest` | body not readable, wrong type, unknown filter or sort field (`args.name`) |
| 400 | SET-1019 | `common.unknownHost` | the name in the address does not belong to this server (`args.host`) |
| 401 | SET-1010 | `security.signInRequired` | no session, or session ended → show the sign-in page |
| 403 | SET-1011 | `common.forbidden` | `args.permission` missing |
| 403 | SET-1012 | `security.passwordChangeRequired` | only `/me`, `/me/password`, `/password-policy`, `/session`, `/info` work until the password is changed |
| 403 | SET-1013 | `common.crossSite` | header `X-Setzerei` missing or `Origin` does not match |
| 404 | SET-1004 | `common.notFound` | does not exist or must not be seen |
| 409 | SET-1005 | `common.changed` | `version` is out of date; `args.version` is the current one |
| 409 | SET-1006 | `common.nameTaken` | also as a field error on `name`/`userName` |
| 422 | SET-1003 | `common.invalid` | see `fields` |
| 428 | SET-1007 | `common.versionRequired` | write without `version`/`If-Match` |
| 429 | SET-1008 | `common.tooManyRequests` | `args.retryAfter` in seconds, also as header `Retry-After` |
| 503 | SET-1009 | `common.setupRequired` | server is not set up yet → show the setup assistant |

All codes: [error-codes.md](error-codes.md).

**Size:** a request body may have 1 MiB unless the endpoint says otherwise; more is 413 `common.tooLarge` (SET-1015).

**Lists:** `GET …?q=&filter.<field>=&sort=-createdAt&limit=100&cursor=…` → `{ "items": [], "next": "…"|null, "total": 12|null }`. `limit` 1–500, default 100. `next` is passed back unchanged as `cursor`; `total` is only counted on the first page (without `cursor`). Filters: `filter.status=active` (equal), `filter.status=active,locked` (one of), `filter.name=~abc` (contains), `filter.lastLoginAt=>=2026-01-01T00:00:00Z`, `<=…`, `>…`, `<…`, `!value` (not equal), `!~abc` (does not contain), `null` / `!null` (empty / not empty); a parameter may be repeated (all must match). A comma inside a value is written `\,`. A search text of more than 20 words, and text with the character U+0000, is a 400.

**Changing:** objects carry `version` (integer) and are answered with `ETag: "<version>"`. `PATCH` changes only the fields that are present and needs `version` in the body or `If-Match`. `DELETE` needs `If-Match` or `?version=`.

**Bulk actions** answer 200 with one result per id: `{ "results": [ { "id": "…", "ok": true }, { "id": "…", "ok": false, "error": { "code", "key", "args" } } ] }`.

**References to people:** `{ "id": "…", "name": "Anna Muster", "kind": "user" }`; for deleted people `id` stays and the name is the one stored at the time. `kind`: `user`, `group`, `apiClient`, `system`, `anonymous`.

**Order of names** follows the database: code points on SQLite, the collation of the database on PostgreSQL. Paging is stable on both.

## 2. Server information

### `GET /info` – without sign-in

```json
{ "product": "Setzerei", "apiVersion": 1, "version": "0.9.0", "setupRequired": false, "demo": false,
  "instanceName": "Werk Süd", "environment": { "kind": "production", "name": null, "color": null },
  "languages": ["en", "de", "es", "fr", "zh-Hans"], "defaultLanguage": "de",
  "insecureTransport": false,
  "login": { "local": true, "providers": [ { "id": "…", "name": "Verzeichnis", "kind": "password" }, { "id": "…", "name": "Firmenkonto", "kind": "redirect", "startUrl": "/api/v1/session/external/…" } ] } }
```

`version` is `null` unless signed in. `environment.kind`: `production`, `test`, `development`, `other`; `name` and `color` (`#rrggbb`) are optional. `insecureTransport` is `true` if this request reached the server unencrypted from another computer: show the permanent notice.

### `GET /system` – permission `operations.system`

```json
{ "version": "0.9.0", "commit": "dc44e84", "plaketteVersion": "1.8.1", "runtime": ".NET 10.0.1", "os": "…", "architecture": "x64",
  "startedAt": "…", "node": "SRV01-4711", "nodes": [ { "id": "SRV01-4711", "startedAt": "…", "seenAt": "…", "version": "0.9.0" } ],
  "database": { "kind": "sqlite"|"postgresql", "version": "3.50.4", "sizeBytes": 123456|null, "schema": [ { "module": "security", "number": 3 } ] },
  "content": { "objects": 12, "bytes": 34567 }, "dataFolderFreeBytes": 12345678, "now": "…", "lastArchiveAt": "…"|null, "lastBackupAt": "…"|null,
  "computers": { "total": 4, "connected": 3, "disconnected": 1, "pending": 0, "updateRequired": 0, "blocked": 0 } }
```

`lastBackupAt` knows only backups made with `setzerei backup`.

`database.sizeBytes` is measured in the background at most every five minutes, because PostgreSQL can take many seconds for it; `null` until the first measurement is finished. `/metrics` uses the same value.

## 3. Setup

Until the first account exists every other endpoint except `/info` answers 503 `common.setupRequired`.

- `GET /setup` → `{ "required": true, "database": { "kind": "sqlite" }, "suggested": { "instanceName": "SRV01", "publicUrl": "http://127.0.0.1:9320", "language": "de", "timeZone": "Europe/Berlin" }, "timeZones": ["Europe/Berlin", …], "passwordPolicy": { … see 4 } }`; after setup only `{ "required": false }`.
- `POST /setup/verify` `{ "code": "ABCD-EFGH-JKLM" }` → 204, or 403 `security.setupCodeWrong` (SET-1020). Case, spaces and hyphens do not matter. Limited to 10 attempts per 5 minutes.
- `POST /setup` → 200 with the same body as `GET /me`; the new administrator is signed in at once.

```json
{ "code": "ABCD-EFGH-JKLM", "instanceName": "Werk Süd", "publicUrl": "https://…"|null, "language": "de", "timeZone": "Europe/Berlin",
  "environment": { "kind": "production", "name": null, "color": null },
  "admin": { "userName": "anna", "displayName": "Anna Muster", "email": null, "password": "…" } }
```

A second call answers 409 `security.setupDone` (SET-1021).

## 4. Sign-in and session

- `GET /session` – never 401: `{ "authenticated": false }` or `{ "authenticated": true, "me": { … } }`. Ask this at start.
- `POST /session` `{ "userName", "password", "provider": null }` → 200 with `me`. Errors: 401 `security.invalidCredentials` (SET-1014; the same for unknown, locked and disabled accounts, a wrong password and an address that has to wait), 429 `common.tooManyRequests` (too many attempts of this address for this account, or for all accounts together). A former session of the same browser ends. At a station that does not allow it: 403 `webapps.methodOff` (SET-5024).
  If the password has expired or was set by an administrator, the sign-in succeeds with `me.passwordChangeRequired = true`.
- `DELETE /session` → 204, or 200 `{ "signOutUrl" }` if the provider wants to end its own session as well: open that address as a normal page navigation. For programs see section 18.
- Providers of the kind `redirect`: open `startUrl` (`GET /session/external/{id}`) as a normal page navigation. The way back ends at `/` with a session, or at `/#/?signInError=<key>` with an error key such as `security.externalSignInFailed`, `security.noAccount` or `security.accountConflict`.
- API clients cannot use the session endpoints, `/me/password` and `/me/sessions`: 409 `security.browserOnly` (SET-1055).
- `GET /password-policy` →

```json
{ "minLength": 12, "requireMixedCase": false, "requireDigit": false, "requireSymbol": false, "forbidUserName": true, "forbidCommon": true, "historyCount": 0, "maxAgeDays": 0 }
```

Password field errors: `security.password.required`, `.tooShort {min}`, `.tooLong {max}`, `.needsUpper`, `.needsLower`, `.needsDigit`, `.needsSymbol`, `.containsUserName`, `.common`, `.reused {count}`, `.same` (equal to the current one), `.wrong` (current password), `.unreadable` (contains characters that are not valid Unicode).

### `GET /me`

```json
{ "id": "…", "kind": "user", "userName": "anna", "displayName": "Anna Muster", "email": null, "source": "local",
  "language": "de"|null, "theme": "system", "timeZone": null, "preferences": { },
  "administrator": true, "permissions": ["library.trashView", "…"],
  "roles": [ { "id": "…", "name": "Administrator", "nameKey": "security.role.administrator" } ], "groups": [ { "id": "…", "name": "Versand" } ],
  "defaultFolderRights": ["see", "read"], "defaultPrinterGroupRights": ["see", "print"],
  "canChangePassword": true, "passwordChangeRequired": false, "passwordExpiresAt": null,
  "session": { "id": "…", "createdAt": "…", "expiresAt": "…", "idleExpiresAt": "…", "idleSeconds": null, "purpose": null }, "version": 3 }
```

`permissions` lists all effective keys; for administrators it is the full catalogue. `theme`: `system`, `light`, `dark`. For API clients `kind` is `apiClient` and `session` is `null`. `session.purpose` is `webapps` in a limited session, see [api-webapps.md](api-webapps.md#stations--webappsstations): it has no permissions, and calls outside the web apps answer 403 `security.limitedSession` (SET-1061). `session.idleSeconds` is set at a shared device: after so many seconds without a request the session ends, whatever the settings say.

- `PATCH /me` `{ "version"?, "displayName"?, "email"?, "language"?, "theme"?, "timeZone"?, "preferences"? }` → `me`. `version` is optional here. `preferences` is a free JSON object per user (column choices, dismissed hints); given keys are merged at the top level, `null` removes a key; 32 KB at most.
- `PUT /me/password` `{ "currentPassword", "newPassword" }` → 200 `me`; ends all other sessions of the user. A wrong current password counts like a failed sign-in; after too many of them 429 `common.tooManyRequests`.
- `GET /me/sessions` → `{ "items": [ Session ] }`; `DELETE /me/sessions/{id}` → 204; `DELETE /me/sessions` ends all others → `{ "ended": 2 }`.
- `GET /me/confirmation` → `{ "method": "password"|"redirect"|"none" }`: how the caller proves once more who they are, for example for a signature. `GET /me/confirmation/start` (method `redirect`, in a window of its own) leads to the provider and back to `/confirmed.html`; the proof is a short-lived cookie for one use.

Session: `{ "id", "user": {id,name,kind}, "current": true, "createdAt", "lastSeenAt", "expiresAt", "idleExpiresAt", "address": "10.0.0.5", "client": "Firefox 146 · Windows", "provider": null }`

## 5. Permission catalogue

`GET /permissions` (any signed-in user) →

```json
{ "areas": [ { "id": "library", "labelKey": "security.area.library" } ],
  "permissions": [ { "key": "library.trashRestore", "area": "library", "labelKey": "security.permission.library.trashRestore",
                     "descriptionKey": "security.permission.library.trashRestore.description", "requires": ["library.trashView"], "elevated": false } ],
  "folderRights": [ { "key": "read", "labelKey": "security.folderRight.read", "descriptionKey": "security.folderRight.read.description", "implies": ["see"] } ],
  "printerGroupRights": [ { "key": "print", "labelKey": "security.printerRight.print", "descriptionKey": "…", "implies": ["see"] } ] }
```

Order in the arrays is display order. `elevated`: holding it amounts to far-reaching control (mark it). When saving, the server adds required and implied rights itself.

Areas: `overview`, `library`, `approval`, `printers`, `print`, `history`, `reports`, `webapps`, `automation`, `variables`, `users`, `operations`, `client`.

| Area | Keys |
|---|---|
| overview | `overview.view` |
| library | `library.deletePublished`, `library.trashView`, `library.trashRestore`, `library.trashPurge`, `library.import` |
| approval | `approval.view`, `approval.manage` |
| printers | `printers.manage`, `printers.manageGroups`, `printers.manageProfiles`, `printers.discover` |
| print | `print.submit`, `print.raw`, `print.priority` |
| history | `history.viewOwn`, `history.viewAll`, `history.viewValues`, `history.reprint`, `history.export`, `history.viewAlerts`, `audit.view`, `audit.export` |
| reports | `reports.view`, `reports.manage` |
| webapps | `webapps.view`, `webapps.manage`, `webapps.stations`, `webapps.handOver` |
| automation | `automation.view`, `automation.manage`, `automation.control` |
| variables | `variables.view`, `variables.manage`, `variables.connections`, `variables.replacements` |
| users | `users.view`, `users.manage`, `roles.manage`, `users.passwordPolicy`, `users.authentication`, `users.sessions`, `apiClients.manage` |
| operations | `operations.settings`, `operations.mail`, `operations.alertsView`, `operations.alerts`, `operations.archive`, `operations.backup`, `operations.sync`, `operations.storage`, `operations.system`, `operations.tasks`, `operations.notices`, `operations.metrics` |
| client | `client.connect`, `client.design`, `client.edit`, `client.print`, `client.forms`, `client.options` |

Folder rights: `see`, `read`, `readDrafts`, `write`, `delete`, `print`, `manage`. Printer group rights: `see`, `print`, `jobs`, `control`, `manage`.

`GET /permissions/targets` (permission `roles.manage`) → `{ "folders": [ { "id", "parentId": null, "name" } ], "printerGroups": [ { "id", "parentId", "name" } ] }` – the trees for the exceptions in a role.

## 6. Users – `users.view` to read, `users.manage` to write

- `GET /users` – filter/sort fields: `userName`, `displayName`, `email`, `source`, `status`, `lastLoginAt`, `createdAt`; `filter.role=<id>`, `filter.group=<id>`. `q` searches user name, display name, e-mail and description. Default sort `displayName`.

  Item: `{ "id", "userName", "displayName", "email", "description", "source": "local", "status": "active", "lockReason": null, "lastLoginAt", "roles": [{id,name}], "groups": [{id,name}], "createdAt", "version" }`. `status`: `active`, `locked`. `lockReason`: `manual`, `failures`, `inactive`, `directory` (locked or gone at the sign-in provider). `source`: `local` or the id of a sign-in provider.
- `GET /users/{id}` → item plus `"language"`, `"passwordChangeRequired"`, `"passwordChangedAt"`, `"passwordExpiresAt"`, `"failedLogins"`, `"blockedAddresses": [ { "address", "until" } ]` (addresses that have to wait after too many wrong passwords; the account itself stays usable from others), `"sessions": 2`, `"updatedAt"`, `"createdBy"`, `"updatedBy"`, `"lastAdministrator": false` (then lock, delete and removal from the role are refused).
- `POST /users` `{ "userName", "displayName"?, "email"?, "description"?, "language"?, "password", "passwordChangeRequired": true, "roleIds": [], "groupIds": [], "status": "active" }` → 201 detail.
- `PATCH /users/{id}` – the same fields without `password`; `roleIds`/`groupIds` replace the whole list. `"status": "active"` also lifts an automatic lock.
- `PUT /users/{id}/password` `{ "password", "passwordChangeRequired": true }` → 204; ends all sessions of the user. Not for the own account (409 `security.notYourself`): use `PUT /me/password`, which asks for the present password.
- `DELETE /users/{id}` → 204. History and audit keep the name.
- `POST /users/bulk` `{ "action": "lock"|"unlock"|"delete", "ids": [] }` → bulk result. `unlock` also lets blocked addresses try again.
- `GET /users/{id}/access` → effective rights with origin:

```json
{ "administrator": false,
  "roles": [ { "id", "name", "status": "active", "direct": true, "viaGroups": [ { "id", "name" } ] } ],
  "permissions": [ { "key": "print.submit", "roles": [ { "id", "name" } ] } ],
  "folders": { "default": ["see"], "overrides": [ { "id", "name", "rights": ["see", "read"] } ] },
  "printerGroups": { "default": [], "overrides": [] } }
```

- `GET /users/{id}/sessions`, `DELETE /users/{id}/sessions` (→ `{ "ended": n }`) – `users.sessions`; ending them needs at least the rights of that user (403 `security.cannotGrant`).
- `GET /users/report?format=json|csv|xlsx` – all users with roles and their origin: `{ "items": [ { "user": {id,name,kind}, "userName", "source", "status", "lastLoginAt", "roles": [ { "id", "name", "status", "direct", "viaGroups": [] } ] } ] }`; `csv` as attachment (`&language=de`).

Errors: 409 `security.lastAdministrator` (SET-1030), 409 `security.notYourself` (SET-1031, lock or delete oneself or reset the own password), 403 `security.cannotGrant` (SET-1032, `args.permissions`: assign a role that has rights the caller lacks, or change an account that has more rights than the caller).

### Picker

- `GET /principals?q=&kind=user|group&limit=50` (signed-in with any of `users.view`, `roles.manage`, `webapps.manage`, `approval.manage`, `operations.alerts`) → `{ "items": [ { "id", "kind", "name", "detail": "anna", "email", "status" } ], "more": true }`.
- `POST /principals/resolve` `{ "names": ["anna", "Versand"], "kind": null }` → `{ "found": [ { "input": "anna", "id", "kind", "name" } ], "missing": ["xyz"], "ambiguous": [] }`.

## 7. Groups – `users.view` / `users.manage`

- `GET /groups` – fields `name`, `email`, `status`, `source`, `createdAt`. Item: `{ "id", "name", "description", "email", "source": "local", "status": "active", "memberCount": 3, "roles": [{id,name}], "createdAt", "version" }`. `status`: `active`, `disabled` (a disabled group passes on nothing).
- `GET /groups/{id}` → plus `"members": [ { "id", "name", "userName", "status" } ]`, `"updatedAt"`, `"createdBy"`, `"updatedBy"`.
- `POST /groups` `{ "name", "description"?, "email"?, "status"?, "memberIds": [], "roleIds": [] }` → 201; `PATCH /groups/{id}`; `DELETE /groups/{id}`; `POST /groups/bulk` (`enable`, `disable`, `delete`).
- `POST /groups/{id}/members` `{ "ids": [] }` and `DELETE /groups/{id}/members/{userId}` → detail (no `version` needed).

## 8. Roles – `users.view` or `roles.manage` to read, `roles.manage` to write

- `GET /roles` – fields `name`, `status`, `createdAt`. Searching and sorting use the name a reader sees, for built-in roles its translation into the language of `Accept-Language`. Item: `{ "id", "name", "nameKey": "security.role.operator"|null, "description", "descriptionKey": null, "builtIn": "operator"|null, "status": "active", "memberCount": 4, "permissionCount": 12, "elevated": false, "createdAt", "version" }`. `builtIn`: `administrator`, `designer`, `approver`, `operator`, `viewer`. As long as a built-in role has not been renamed or described, `nameKey`/`descriptionKey` are set: show the translation. Everywhere else roles are named by `{ "id", "name", "nameKey" }`.
- `GET /roles/{id}` →

```json
{ "id", "name", "nameKey", "description", "descriptionKey", "builtIn", "status", "editable": true, "version",
  "permissions": ["print.submit"],
  "folderRights": { "default": ["see", "read", "print"], "overrides": [ { "id": "<folderId>", "name": "Versand", "rights": [] } ] },
  "printerGroupRights": { "default": ["see", "print"], "overrides": [] },
  "members": [ { "id", "kind": "user"|"group"|"apiClient", "name", "status" } ],
  "createdAt", "updatedAt", "createdBy", "updatedBy" }
```

  An exception with `"rights": []` means “none” and is not the same as no exception. An exception replaces the inherited set and applies to all subfolders until the next exception. An override whose target no longer exists has `"name": null`.
- `POST /roles` `{ "name", "description"?, "status"?, "permissions": [], "folderRights"?, "printerGroupRights"?, "members": [ { "kind", "id" } ] }` → 201. `PATCH /roles/{id}` with the same fields (each one replaces its whole value). `DELETE /roles/{id}`: built-in roles cannot be deleted (409 `security.roleBuiltIn`, SET-1033).
- `POST /roles/{id}/duplicate` `{ "name" }` → 201 (without members).
- `POST /roles/bulk` (`enable`, `disable`, `delete`).
- `POST /roles/{id}/members` `{ "members": [ { "kind", "id" } ] }`, `DELETE /roles/{id}/members/{kind}/{memberId}` → detail.

The role `administrator` always has all rights, is always active and only its members can be changed (409 `security.administratorFixed`, SET-1034; `editable` is `false`).

## 9. Sessions of all users – `users.sessions`

`GET /sessions` – fields `createdAt`, `lastSeenAt`, `filter.user=<id>`; items as in section 4. `DELETE /sessions/{id}` → 204; for a user who has more rights than the caller 403 `security.cannotGrant`.

## 10. API clients – `apiClients.manage`

- `GET /api-clients` – fields `name`, `status`, `expiresAt`, `lastUsedAt`, `createdAt`. Item: `{ "id", "name", "description", "contact", "status": "active"|"disabled", "expired": false, "expiresAt": null, "allowedNetworks": ["10.0.0.0/8"], "requestsPerMinute": 600, "roles": [{id,name,nameKey}], "keys": [ { "id", "prefix": "stz_3f9a", "createdAt", "expiresAt": null, "lastUsedAt": null } ], "lastUsedAt", "lastUsedAddress", "createdAt", "createdBy", "version" }`.
- `GET /api-clients/{id}` → the same.
- `POST /api-clients` `{ "name", "description"?, "contact"?, "roleIds": [], "expiresAt"?, "allowedNetworks": [], "requestsPerMinute"?, "status"? }` (`expiresAt` in the future, otherwise `common.notInFuture`) → 201 `{ "client": { … }, "key": "stz_…" }`. **The key is only in this answer.**
- `PATCH /api-clients/{id}`, `DELETE /api-clients/{id}`, `POST /api-clients/bulk` (`enable`, `disable`, `delete`).
- `POST /api-clients/{id}/keys` `{ "graceHours": 24 }` → `{ "client", "key" }`; the previous keys expire after the grace period (0 = at once, 720 at most).
- `DELETE /api-clients/{id}/keys/{keyId}` → client.

An empty `allowedNetworks` allows every address. `requestsPerMinute` 0 = no limit.

## 11. Audit log – `audit.view`

- `GET /audit` – newest first (`sort` only `-number` or `number`). Filters: `number`, `at`, `area`, `action`, `result`, `actorKind`, `actor` (id), `address`, `targetType`, `target` (id); `q` searches actor, target name and address. Item:

```json
{ "number": 412, "at": "…", "area": "security", "action": "user.updated", "result": "success",
  "actor": { "id": "…", "name": "Anna Muster", "kind": "user", "address": "10.0.0.5", "apiClientId": null },
  "target": { "type": "user", "id": "…", "name": "bernd" },
  "changes": [ { "field": "status", "old": "active", "new": "locked" } ], "details": { }, "node": "SRV01-4711" }
```

  Text keys: `audit.area.<area>`, `audit.action.<action>`, `audit.target.<type>`. `result`: `success`, `failure`. Secrets appear as `{ "field": "password", "secret": true }` without values.
- `GET /audit/{number}` → item plus `"hash"`, `"previousHash"`.
- `GET /audit/facets` → `{ "areas": ["security"], "actions": ["session.created"], "targetTypes": ["user"] }` (what occurs).
- `POST /audit/verify` → `{ "ok": true, "checked": 412, "firstNumber": 1, "lastNumber": 412, "lastHash": "9f2c…", "problem": null }`; `problem`: `{ "number": 17, "kind": "changed"|"missing"|"truncated"|"unsealed" }` (`unsealed`: the seal at the end of the chain does not match). `lastHash` together with `lastNumber`, noted down outside the server, proves the state later. 409 `audit.verifyRunning` (SET-1060) while another check runs.
- `GET /audit/export?format=csv|jsonl&language=de` + same filters – `audit.export`, attachment.

Actions of the foundation: `setup.completed`, `session.created`, `session.failed`, `session.ended`, `session.denied`, `user.created|updated|deleted|locked|unlocked`, `user.passwordChanged`, `user.passwordReset`, `group.created|updated|deleted`, `role.created|updated|deleted`, `apiClient.created|updated|deleted|keyCreated|keyDeleted`, `settings.updated`, `announcement.created|updated|deleted`, `task.started`, `audit.exported`, `audit.verified`, `audit.sealed`, `backup.created`, `backup.restored`.

## 12. Settings

- `GET /settings` → `{ "items": [ { "key": "security.sessions", "module": "security", "permission": "users.authentication", "labelKey": "settings.security.sessions", "descriptionKey": "settings.security.sessions.description", "fields": ["absoluteDays", …], "version": 2, "updatedAt", "updatedBy": {id,name,kind}|null } ] }` – only sections the caller may change. `version` 0 = never changed.
- `GET /settings/{key}` →

```json
{ "key": "security.sessions", "version": 2, "labelKey": "…", "descriptionKey": "…",
  "value": { "idleMinutes": 60, "maxHours": 12 }, "defaults": { "idleMinutes": 60, "maxHours": 12 },
  "fields": [ { "name": "idleMinutes", "type": "integer", "labelKey": "settings.security.sessions.idleMinutes",
                "descriptionKey": "settings.security.sessions.idleMinutes.description", "required": true, "min": 5, "max": 1440, "maxLength": null, "options": null, "unitKey": "common.unit.minutes" } ] }
```

  `type`: `string`, `text` (several lines), `integer`, `number`, `boolean`, `enum` (`options: [ { "value", "labelKey" } ]`), `list` (list of strings), `secret`, `color`, `language`, `timeZone`, `email`, `url`, `object` (own editor needed). A secret is returned as `{ "set": true }`; when writing, a string sets it, `null` or `{ "set": true }` keeps it and `""` removes it. A field with `permission` needs this permission in addition to that of the section: changing it without is 403, and going back to the defaults keeps its value.
- `PUT /settings/{key}` `{ "version": 2, "value": { … } }` → the new state. Missing fields keep their value.
- `DELETE /settings/{key}?version=2` → back to the defaults, answers with the new state.

Sections of the foundation: `operations.general` (instanceName, publicUrl, defaultLanguage, timeZone, environmentKind, environmentName, environmentColor), `operations.backup` (enabled, hour, keep), `security.sessions` (idleMinutes, maxHours), `security.passwords` (as in section 4 plus lockAfterFailures, lockMinutes, inactiveLockDays), `security.login` (attemptsPerMinute per account and address; all accounts together get five times as many per address). `lockAfterFailures` wrong passwords make an address wait `lockMinutes` for this account; with `lockMinutes` 0 the account is locked for everybody until an administrator unlocks it.

## 13. Events (server-sent events)

`GET /events?topics=notices,jobs` – `text/event-stream`, use `EventSource`.

- First event `ready`: `{ "topics": ["notices"], "denied": ["jobs"] }`. Unknown topics are in `denied`, too.
- After that `event: <topic>`, `data: <JSON>`. Objects are hints and may be incomplete; `{ "refresh": true }` means “load again”.
- `event: end`, `data: { "reason": "session"|"shutdown"|"rights" }`: `session` → sign in again, `rights` → connect again (the topics were checked anew), `shutdown` → connect again after a pause.
- A comment line every 15 seconds keeps the connection open. After a reconnect the client reloads what it shows; events are not repeated. At most 20 connections per session (429 `operations.tooManyStreams`, SET-7021).

| Topic | Needs | Data |
|---|---|---|
| `me` | – | `{ "change": "rights"\|"profile"\|"sessions" }` → load `/me` again |
| `notices` | – | `{ "refresh": true }` |
| `users` | `users.view` | `{ "type": "user"\|"group"\|"role", "id", "change": "created"\|"updated"\|"deleted" }` |
| `apiClients` | `apiClients.manage` | `{ "id", "change" }` |
| `settings` | – | `{ "key", "version" }` |
| `audit` | `audit.view` | `{ "number" }` |
| `tasks` | `operations.tasks` | `{ "name", "state" }` |
| `backups` | `operations.backup` | `{ "state": "requested"\|"idle" }` |
| `computers` | – | `{ "type": "computer"\|"site", "id", "change" }` for computers the session may see |
| `automation` | `automation.view` | `{ "id", "run"?, "change"? }`, `id` is the automation, `run` a run of it |
| `jobs` | – | `{ "id", "state", "from", "printerId" }` for jobs the session may see, see [print-api.md](print-api.md) |
| `sync` | `operations.sync` | `{ "type", "id", "source"?, "change" }`, see [api-exchange.md](api-exchange.md) |
| `imports` | `library.import` | `{ "id", "change" }` |
| `webapps` | `webapps.view` | `{ "id", "change" }`, see [api-webapps.md](api-webapps.md) |
| `webapps.stations` | `webapps.stations` | `{ "id", "change" }` |

Other modules add `library`, `approval`, `printers`, `history`, `alerts`, `variables`.

## 14. Notices

- `GET /notices` → `{ "items": [ { "id": "transport.insecure", "severity": "info"|"warning"|"critical", "key": "operations.notice.insecure", "args": { }, "text": null, "link": "#/verwaltung/…"|null, "dismissible": true, "since": "…" } ] }`, most severe first. `text` is set for announcements (plain text, show it as is) – then `key` is `null`.
- `POST /notices/{id}/dismiss` → 204 (per user; critical ones 409 `operations.noticeNotDismissible`, SET-7010).

| Id | Key | Severity |
|---|---|---|
| `transport.insecure` | `operations.notice.insecure` | critical, only for requests that arrived unencrypted over the network |
| `audit.broken` | `audit.notice.broken` | critical |
| `secrets.unreadable` | `operations.notice.secretsUnreadable` `{places}` | critical |
| `task.failed.<name>` | `operations.notice.taskFailed` `{task}` | warning |
| `disk.low` | `operations.notice.diskLow` `{megabytes}` | warning, critical |
| `demo` | `operations.notice.demo` | info |
| `certificate.expiring.<date>` | `operations.notice.certificateExpiring`, `operations.notice.certificateExpired` `{days, date}` | warning, critical |
| `printing.unclear:<time>` | `printing.notice.unclear` `{count}` | warning |
| `clients.news` | `clients.notice.news` `{count}` | info, for people who watch files or folders |
| `announcement.<id>.<version>` | – (`text`) | as chosen; a changed announcement appears again |


Announcements by the administrator – `operations.notices`: `GET /announcements` → `{ "items": [ { "id", "text", "severity", "startsAt": null, "endsAt": null, "active": true, "createdAt", "createdBy", "version" } ] }`, `POST /announcements`, `PATCH /announcements/{id}`, `DELETE /announcements/{id}`.

## 15. Tasks – `operations.tasks`

- `GET /tasks` → `{ "items": [ { "name": "security.sessions.cleanup", "labelKey": "tasks.security.sessions.cleanup", "intervalSeconds": 900, "state": "idle"|"running", "lastStartedAt", "lastFinishedAt", "lastDurationMs", "lastResult": "success"|"failure"|null, "lastError": null, "nextRunAt", "node": "SRV01-4711"|null } ] }`
- `POST /tasks/{name}/run` → 202; 409 `operations.taskRunning` (SET-7011) if it is running.

**Backups** – `operations.backup`: `GET /operations/backups` → `{ "supported", "enabled", "hour", "keep", "pending", "error", "folder", "items": [ { "name", "kind": "manual"|"automatic"|"beforeUpgrade"|"beforeRestore", "createdAt", "bytes" } ] }`; with PostgreSQL `supported` is `false`. `POST /operations/backups` → 202, makes one in the background; 409 `operations.backupUnsupported` (SET-7012). Files are neither downloaded nor deleted through the API.

## 16. Outside `/api/v1`

`GET /health/live`, `GET /health/ready` (200/503, body `{ "status": "ok"|"unavailable" }`, no details), `GET /metrics` (Prometheus text; loopback or `operations.metrics`), `GET /i18n/index.json` → `{ "modules": ["common", …] }` (the text modules that exist).

Inside `/api/v1`: `GET /openapi.json` and `GET /third-party-notices` (plain text), both signed-in.

## 17. Text keys used by the server

The server sends keys with their values. Finished sentences come only as `message` of an error, from `POST /client/texts` and from the print API in the form of Plakette. A placeholder may itself be a text, `{ "key", "args" }`, or a list of texts; it is translated first. The browser needs these in `wwwroot/i18n`; the ones marked with * are also read by the server for exports.

| Keys | Placeholders |
|---|---|
| every key in [error-codes.md](error-codes.md) | the `args` named there |
| `common.required`, `common.unknownValue`, `common.wrongType`, `common.controlCharacters`, `common.emailInvalid`, `common.urlInvalid`, `common.colorInvalid`, `common.languageUnknown`, `common.timeZoneUnknown`, `common.endBeforeStart`, `security.userNameInvalid` | – |
| `common.tooLong`, `common.tooMany` | `max` |
| `common.outOfRange` | `min`, `max` |
| `common.unknownField` | `name` |
| `common.unknownReference` | `ids` |
| `common.networkInvalid` | `value` |
| `security.password.…` | section 4 |
| `security.area.<area>`, `security.permission.<key>` and `….description`, `security.folderRight.<right>` and `….description`, `security.printerRight.<right>` and `….description` | – |
| `security.role.<builtIn>`* and `….description` | – |
| `security.status.active`*, `.locked`*, `.disabled`* | – |
| `security.report.userName`*, `.displayName`*, `.source`*, `.status`*, `.lastLoginAt`*, `.role`*, `.roleStatus`*, `.via`*, `.direct`* | – |
| `audit.column.<column>`* with `number`, `at`, `area`, `action`, `result`, `actor`, `actorKind`, `address`, `targetType`, `target`, `changes`, `details`, `node` | – |
| `audit.area.<area>`*, `audit.action.<action>`*, `audit.result.<result>`*, `audit.actorKind.<kind>`*, `audit.target.<type>`* | – |
| `audit.notice.broken` | `number` |
| `operations.notice.…` | section 14 |
| `settings.<section>`, `settings.<section>.<field>`, both with `….description`, and `settings.<section>.<field>.<option>` | – |
| `common.unit.<unit>` (`minutes`, `hours`, `days`, …) | – |
| `tasks.<name>` with `audit.verify`, `data.content.cleanup`, `data.optimize`, `operations.backup`, `operations.notices.cleanup`, `printing.cleanup`, `security.accounts.inactive`, `security.sessions.cleanup` | – |

## 18. Sign-in providers – `users.authentication`

How to set them up: [sign-in.md](sign-in.md).

- `GET /providers`, `GET|PATCH|DELETE /providers/{id}`, `POST /providers`. Item: `{ "id": "company", "name", "kind": "ldap"|"oidc", "enabled", "position", "createUsers", "roles": [{id,name}], "ldap": {…}|null, "oidc": {…}|null, "hasSecret", "userCount", "groupCount", "lastSync": { "at", "ok", "checked", "updated", "locked", "unlocked", "error" }|null, "version", … }`. The `id` is chosen when creating (2–40 characters) and is part of the callback address. Written with `roleIds` and `secret` (password of the service account or client secret; `null` removes it, leaving it out keeps it). Deleting is refused while accounts belong to the provider: 409 `security.providerInUse`.
- `POST /providers/test` `{ "id"?, "provider"?, "userName"?, "password"? }` → `{ "ok", "steps": [ { "step", "ok", "milliseconds", "detail" } ], "person": { "subject", "userName", "displayName", "email", "outcome", "groups", "claims" }|null }`. Works with unsaved settings; nobody is signed in and nothing is stored. A stored secret is only used if the server it goes to is unchanged.
- `GET /providers/{id}/try` (page navigation) signs in at an external provider without starting a session and returns to the page of the provider with a sealed result, which `POST /providers/{id}/trial` `{ "result" }` opens.
- `POST /providers/{id}/sync` → result of the comparison; 409 `security.syncRunning`.
- `GET /providers/{id}/callback-url` → `{ "url" }`. `GET /providers/{id}/directory-groups?q=` searches the directory (LDAP).
- `GET /providers/{id}/groups`, `POST /providers/{id}/groups` `{ "externalId", "name", "roleIds" }`, `DELETE /providers/{id}/groups/{groupId}`: linked groups.

## 19. Programs signed in with the account of a person

The sign-in itself is described in [sign-in.md](sign-in.md#for-developers): `POST /client/sign-in`, `POST /client/token`, `POST /client/refresh` (all without sign-in), `DELETE /client/session`.

- In the browser: `GET /client/requests/{code}` → `{ "userCode", "program", "version", "device", "address", "createdAt", "expiresAt" }`, `POST /client/requests/{code}/approve`, `POST /client/requests/{code}/deny` → 204. Needs `client.connect`.
- `GET /me/programs`, `DELETE /me/programs/{id}`: the own ones.
- `GET /programs`, `DELETE /programs/{id}`, `POST /programs/bulk` `{ "action": "revoke", "ids" }`, `GET /users/{id}/programs` – `users.sessions`. Item: `{ "id", "user", "program", "version", "device", "address", "createdAt", "lastUsedAt", "expiresAt", "current" }`.

Permissions marked `elevated` never apply to a program, whoever has signed it in.

**For the program itself:**

- `GET /client/compatibility?program=Plakette&version=1.7.0&api=1` – without sign-in → `{ "product", "apiVersion", "minimumApiVersion", "features": ["changes", "print", …], "fit": "ok"|"clientTooOld"|"serverTooOld", "minimumVersion", "message" }`. `minimumVersion` and `message` come from the settings `clients.programs`.
- `GET /client/session` → `{ "user", "permissions", "serverVersion", "plaketteVersion", "serverName", "environment": { "kind": "production"|"test"|…, "name", "color" }, "library" }`; `library` as in `GET /library/info`. A program should show an environment other than production.
- `POST /client/texts` `{ "items": [ { "key": "library.checkedOut", "args": { … } } ] }` → `{ "items": ["…"] }`, the sentences in the language of `Accept-Language`, at most 100. Meant for reasons that arrive as `key` and `args`, such as `actions` of a file.

A .NET library for all of this: [client.md](client.md).

## 20. Devices on the network drive

The drive itself is described in [network-drive.md](network-drive.md). Each device has a key that works only there.

- `GET /me/devices`, `DELETE /me/devices/{id}`: the own ones. `POST /me/devices` `{ "name": "Notebook" }` (needs `client.connect`) → 201 `{ "device", "userName", "key" }`; the key appears only in this answer. At most 20 per person, otherwise 409 `security.tooManyDevices` (SET-1049).
- `GET /devices`, `DELETE /devices/{id}`, `POST /devices/bulk` `{ "action": "revoke", "ids" }`, `GET /users/{id}/devices` – `users.sessions`. Item: `{ "id", "user", "name", "createdAt", "lastUsedAt", "address", "client", "expiresAt" }`.
- `GET /me/drive` → `{ "status": { "enabled", "allowed", "commentRequired", "refusals": [ { "at", "device", "path", "action", "error" } ], "waiting": [ { "id", "name", "path", "savedAt", "open" } ] }, "path": "/dav/", "secure": true, "address": "https://labels.example"|null }`. `address` is the public address of the server for programs, `null` if none is entered; then the one in the browser applies. `waiting` are saved states that still have to be checked in. `DELETE /me/drive/refusals` clears the list.

Settings: `clients.drive` (`enabled`, `mergeMinutes`), `security.devices` (`idleDays`, `maxDays`).

## 21. Watching files and folders

- `GET /me/watches` → `{ "items": [ { "kind": "file"|"folder", "id", "name", "path", "mail", "createdAt" } ] }`; `name` is `null` if the person cannot see it any more.
- `PUT /me/watches/{kind}/{id}` `{ "mail": true }`, `DELETE /me/watches/{kind}/{id}` → 204. A folder includes everything below it. At most 100, otherwise 409 `clients.tooManyWatches` (SET-8010).
- `GET /me/watches/news` → `{ "items": [ { "change", "path", "unseen" } ], "unseen": 3, "position": 1234 }`, changes by others, newest first, at most 100. `change` as in [api-library.md](api-library.md#9-changes).
- `POST /me/watches/seen` `{ "position": 1234 }` → 204: everything up to there has been seen.

Mails collect the news of a few minutes and go only to people who can still see the file.
