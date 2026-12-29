# Sync, import and storage API

Conventions as in [api-foundation.md](api-foundation.md). How it works for people: [environments.md](environments.md).

## 1. Servers that may fetch here – `operations.sync`

| Request | |
|---|---|
| `GET /sync/partners` | list; filters and sort fields `name`, `enabled`, `lastUsedAt`, `createdAt` |
| `POST /sync/partners` | `{ "name", "folderIds": null, "parts": { "webApps", "automations", "variables", "connections" }, "networks": [], "expiresAt": null }` → 201 `{ "partner", "key" }`. `folderIds: null` = everything approved. The key is shown only here |
| `GET`, `PATCH`, `DELETE /sync/partners/{id}` | `PATCH` also `enabled` |
| `POST /sync/partners/{id}/key` | new key, the old one ends at once |
| `POST /sync/partners/bulk` | `enable`, `disable`, `delete` |

`Partner`: `id`, `name`, `enabled`, `folders` (`[{ "id", "path" }]` or `null`), `parts`, `networks`, `expiresAt`, `expired`, `keyStart`, `keyCreatedAt`, `lastUsedAt`, `lastUsedAddress`, `lastUsedName`, `createdAt`, `createdBy`, `updatedAt`, `version`.

`GET /sync/instance` → `{ "id" }`, the identity of this server. `POST /sync/instance/renew` gives a copy its own.

## 2. What a target reads

`Authorization: Bearer <key>`; no other permission applies and no session is created. A wrong, revoked or expired key, or a wrong network, gives 401 SET-7500.

| Request | |
|---|---|
| `GET /sync/feed/hello` | `format`, `instance`, `name`, `environment`, `version`, `partner`, `parts` |
| `GET /sync/feed/manifest` | folders, files with their approved revision, `withdrawn` files, other objects without secrets |
| `GET /sync/feed/content/{sha256}` | bytes of a file from the manifest; anything else is 404 SET-7501 |

`withdrawn`: `[{ "id", "reason", "by", "at" }]`, files whose approval was withdrawn and that have no approved revision now. `revision.via`: identities of all servers a revision has passed, oldest first, at most 64. A target leaves out what has passed it before. If the key covers only some folders, files and folders outside them are named without their path.

`format` is 1. A target refuses a higher one (SET-7514).

## 3. Sources – `operations.sync`

| Request | |
|---|---|
| `POST /sync/sources/probe` | `{ "url", "key", "certificate"? }` or `{ "id" }` → `{ "source", "folders", "rootFiles", "objects" }`; stores nothing. An unknown certificate is 502 SET-7511 with its `fingerprint`, `subject` and `until` in `args` |
| `GET /sync/sources` | list; `name`, `enabled`, `createdAt` |
| `POST /sync/sources` | `{ "name", "url", "key", "certificate"?, "definition" }` → 201 |
| `GET`, `PATCH`, `DELETE /sync/sources/{id}` | the key is never returned; `DELETE` keeps the files and lifts their protection |
| `POST /sync/sources/bulk` | `enable`, `disable`, `delete` |
| `POST /sync/sources/{id}/preview` | 202, starts a comparison |
| `GET`, `PUT /sync/sources/{id}/mappings` | `{ "items": [{ "kind", "remoteId", "localId" }] }`; `kind`: `file`, `folder`, `printer`, `printerGroup`, `connection`, `replacement`, `webhook` |

`definition`: `folders` (ids at the source or `null`), `parts`, `targetFolderId`, `protect`, `retire`, `onConflict` (`ask`, `take`), `schedule` (`{ "kind": "times", "times": ["06:00"], "days": ["monday"] }`, `{ "kind": "interval", "minutes": 60 }` or `null`).

`Source` adds `remote` (last answer of `hello`), `targetPath`, `nextRunAt`, `lastCheckAt`, `lastError`, `lastRun`, `openRun`, `files`, `gone`, `withdrawn`, `unmapped`.

## 4. Runs – `operations.sync`

| Request | |
|---|---|
| `GET /sync/runs`, `GET /sync/runs/{id}` | filters `source`, `state`, `occasion`, `createdAt` |
| `GET /sync/runs/{id}/items` | filters `kind`, `action`, `state`, `conflict`; sort `position` |
| `PUT /sync/runs/{id}/decisions` | `{ "items": [{ "id", "decision": "take"\|"keep"\|"rename"\|"retire"\|null }] }` while the state is `ready` |
| `POST /sync/runs/{id}/start`, `/cancel`, `/resume` | |

`state`: `planning` → `ready` → `running` → `done`, `partial` (something failed or has no decision), `failed`, `canceled`. A preview becomes `outdated` through a newer one or changed settings. `failed`, `canceled` and `partial` can be resumed. `cancel` also ends a comparison. `start` and `resume` read the manifest again: what the source no longer offers fails with SET-7526, what it offers in another state with SET-7527.

`Item`: `kind` (`folder`, `file`, `connection`, `variable`, `webApp`, `automation`), `path`, `action` (`add`, `update`, `move`, `properties`, `retire`, `restore`, `link`, `gone`, `withdrawn`), `changes`, `conflict` (`nameTaken`, `localChanges`, `deletedHere`, `otherSource`, `unmapped`, `older`, `withdrawn`), `choices`, `decision`, `state` (`pending`, `waiting`, `done`, `kept`, `failed`, `info`), `remoteNumber`, `localNumber`, `localId`, `publisher`, `publishedAt`, `withdrawnAt`, `withdrawnBy` (reason in `comment`), `missing`, `error`. `older` and `withdrawn` are never decided by `onConflict`.

Changing a protected file, moving or deleting it is 409 SET-7530. `File` carries the name of the source in `protectedBy` of its detail, `Folder` as well.

`GET /library/files/{id}/origin` (right `read`) → `{ "source", "protected", "goneAt", "withdrawnAt", "revisions": [{ "revisionId", "revision", "kind": "sync"\|"import", "sourceName", "number", "author", "authoredAt", "publisher", "publishedAt", "approvals", "fetchedAt", "verified", "importedBy" }] }`. `verified` is `false` for everything an archive says about itself.

Event topic `sync` (`operations.sync`): `{ "type": "partner"\|"source"\|"run", "id", "source"?, "change" }`. Operational event `sync.withdrawn` (warning) once per withdrawn approval, with `name`, `count` and `files`.

## 5. Archive and import – `library.import`

`POST /library/export` `{ "folderIds": [], "fileIds": [], "all": false, "revisions": true }` → ZIP. It contains only what the caller may read, also empty folders with their notes and tags. An index that is not valid is refused as a whole with SET-7540; `args.detail` names the place, for example `files[3].revisions[0].sha256`.

| Request | |
|---|---|
| `POST /imports` | `{ "name"?, "way": "upload" }` or `{ "way": "folder", "root", "path" }`, with `options` → 201 |
| `PUT /imports/{id}/files?path=Images/logo.png` | one file per request, the body is its content; a ZIP is unpacked |
| `POST /imports/{id}/check` | 202; for `folder` it starts by itself, and each further call reads the folder again |
| `GET /imports/{id}` | `state`, `summary` (numbers, `missing` files, `folders`), `done`, `total`, `ignored` and `ignoredPaths` (the first 100) |
| `GET /imports/{id}/items` | filters `kind`, `state`, `severity`, `outcome`, `existing` |
| `POST /imports/{id}/selection` | `{ "ids", "include" }` |
| `PATCH /imports/{id}` | `name`, `options`, `version` |
| `POST /imports/{id}/start`, `/cancel` | `start` also continues a stopped import; needs `If-Match` |
| `GET /imports/{id}/items/export?format=csv\|xlsx\|jsonl` | the report |
| `DELETE /imports/{id}`, `POST /imports/bulk` | the report; imported files stay |
| `GET /imports/folders`, `GET /imports/folders/browse?root=&path=` | approved folders on the server, their subfolders and ZIP files |

`options`: `targetFolderId`, `existing` (`skip`, `revise`, `rename`), `versions`, `printers`, `enablePrinters`, `variables`. Creating files needs `write` on the target folder, printers `printers.manage`, variables `variables.manage`; without them the items are refused, not the import. Only the person who started an import sees it; for everybody else, administrators included, it does not exist (404), and events about it are not sent to them. `kind` of an item: `folder`, `file`, `printer`, `variable`.

`state`: `collecting` → `checking` → `ready` → `running` → `done`, `partial`, `failed`, `canceled`. Uploading a file in the state `ready` goes back to `collecting`.

Settings section `exchange.imports`: `folders`, `maxMegabytes`, `maxFiles`, `keepDays`. Event topic `imports` (`library.import`): `{ "id", "change" }`.

## 6. Storage – `operations.storage`

- `GET /operations/storage` → `database`, `databaseBytes`, `freeBytes`, `backups`, `backupBytes`, `logBytes`, `library`, `addedBytes` (30 days), `areas`, `folders`, `files`, `retention`, `drafts` (the nightly rule).
- `GET /operations/storage/drafts?keep=20&days=30` → what a rule would remove: `files`, `revisions`, `bytes`, `inUse`, `items`. Changes nothing.
- `POST /operations/storage/drafts/cleanup` `{ "keep", "days" }` → the same form, done.

Approved revisions, the latest one, revisions in an approval and those a job, a sync or an import still needs are never removed.
