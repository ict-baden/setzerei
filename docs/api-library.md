# Library API

Folders, files, revisions, previews and the recycle bin. Conventions, errors, lists and bulk answers are the same as in [api-foundation.md](api-foundation.md). Base path `/api/v1/library`. The machine-readable form is generated at `/api/v1/openapi.json`.

The live topic `library` announces changes: `{ "type": "file"|"folder"|"trash", "id": "…", "folderId": "…"|null, "change": "created" }`. `change` is `created`, `revised`, `saved`, `checkedOut`, `checkedIn`, `unlocked`, `updated`, `moved`, `published`, `trashed` or `restored`; for `trash` there is only the type. Treat values you do not know as “something changed”.

## 1. Rights

Rights are given per role and folder (`see`, `read`, `readDrafts`, `write`, `delete`, `print`, `manage`) and are inherited by subfolders until a folder has an entry of its own. What the caller may not see is 404. Folders that only lead to a visible folder are listed with `"passage": true` and an empty list of rights.

A caller without `readDrafts` or `write` gets the approved revision in folders with an approval process and nothing about the drafts. Retired files do not exist for such a caller. Approval itself: [api-approval.md](api-approval.md).

## 2. Folders

| Request | |
|---|---|
| `GET /folders` | `{ "rootRights": […], "rootFileCount": 0, "rootWorkflowId": null, "items": [Folder] }`, parents before children |
| `POST /folders` | `{ "parentId": null, "name": "Versand", "description": null, "tags": [] }` → 201 `Folder` |
| `GET /folders/{id}` | `Folder` |
| `PATCH /folders/{id}` | `name`, `description`, `tags` and `version` |
| `DELETE /folders/{id}` | to the recycle bin with everything in it; `If-Match` or `?version=` |
| `GET /folders/{id}/rights` | rights of all roles; `root` as id means the library itself. Permission `roles.manage` |
| `PUT /folders/{id}/rights` | `{ "roles": [ { "roleId": "…", "version": 3, "rights": ["see", "read"] } ] }`; `"rights": null` removes the entry, the role inherits again |

`Folder`: `id`, `parentId`, `name`, `path`, `description`, `tags`, `workflowId`, `rights`, `passage`, `protectedBy`, `fileCount`, `createdAt`, `createdBy`, `updatedAt`, `updatedBy`, `version`.

Role on a folder: `roleId`, `name`, `nameKey`, `administrator`, `status`, `memberCount`, `inherited` (rights that apply without an entry here), `inheritedFrom` (`{ "id", "name" }` or `null` for the default of the role), `own` (rights set here or `null`), `version`.

## 3. Files

| Request | |
|---|---|
| `GET /files` | list; `folder=<id>` or `root`, `deep=true` with subfolders, `content=true` searches inside templates as well |
| `POST /files?folder=&path=&name=&conflict=&comment=` | upload; the body is the file. 201 for a new file, otherwise 200 |
| `POST /files/example` | `{ "folder": id\|null, "language"? }` → a small example template with two fields and a barcode, created like an upload; a further one gets a number in its name |
| `GET /files/find?path=Versand/Paket.plakette` | a file by its path; the extension `.plakette` may be missing |
| `GET /files/{id}` | `FileDetail` |
| `PATCH /files/{id}` | `name`, `description`, `tags`, `retired` and `version`; no new revision. `comment` gives the reason for retiring or activating and goes to the audit log |
| `DELETE /files/{id}` | to the recycle bin |
| `GET /files/{id}/content?revision=` | the bytes with `ETag` (check value of the content); with `If-None-Match` 304 if nothing changed. Without `revision` the latest one the caller may read, `working` for the own working copy |
| `PUT /files/{id}/content?comment=` | store a new revision; with `If-Match` only if the file still has this version |
| `GET /files/{id}/revisions` | newest first. `origin` says where a revision came from (`saved` = by a program on the network drive), `saves` how many saves it combines |
| `GET /files/{id}/revisions/{revision}` | one revision by number, id, `latest` or `published` |
| `GET /files/facets/{field}?folder=&deep=&q=` | values that really occur, most frequent first: `{ "items": [ { "value", "label", "labelKey", "count" } ] }`. Fields: `tag`, `step`, `printer`, `font`, `barcodeType`, `variable`. `q` searches these values, filters work as for the list |
| `POST /usage` | `{ "fileIds": […], "folderIds": […] }` → web apps, automations and data connections that use them, see [api-data.md](api-data.md#used-in) |
| `GET /files/{id}/history?limit=100` | what happened to the file, from the audit log |

Filters and sort fields of the list: `name`, `kind`, `size`, `createdAt`, `updatedAt`, `retired`, `checkedOutBy`; filters only: `tag`, `published`, `draft`, `problems`, `description`, `updatedBy`, `step`.

**Search inside templates.** These filters look at the labels: `width` and `height` in mm (`>=100`), `printer`, `font`, `text`, `textName`, `barcode` (content), `barcodeName`, `barcodeType`, `image` (path), `imageName`, `variable` (name), `variableType`, `variableDescription`, `variablePrompt`, `variableDefault`. All conditions apply together. Without the right to see drafts they look at the approved revision, and only in folders whose files the caller may read.

The same can be written into `q`: `text:"handle with care" width:>=100 barcodeType:code128 parcel`. A word without a known field name before the colon stays a normal word.

**Printer commands.** A template may contain commands that go to the printer unchecked. Storing a file whose commands are new or changed needs `print.raw`, otherwise the answer is 403 SET-2023. Files that keep the commands they had can be stored by everybody with `write`.

**Upload.** `path` names folders below `folder`; missing ones are created if the caller has `write`. `conflict` decides what happens if the name is taken: `error` (409 `common.nameTaken`), `revision` (new revision; same content changes nothing) or `rename` (“Name (2)”). The answer is `{ "result": "created"|"revised"|"unchanged", "file": FileDetail }`. The size limit and the accepted extensions are in `GET /info`.

`File`: `id`, `folderId`, `name`, `path`, `kind` (`template`, `image`, `font`, `data`, `other`), `description`, `tags`, `revisionId`, `revision`, `publishedRevision`, `size`, `contentSha256`, `width` and `height` in mm, `retired`, `checkedOut` (`{ "by", "since", "mine", "savedAt" }` or `null`), `state` (step of the approval or `null`), `issue` (severity of the worst finding or `null`), `createdAt`, `createdBy`, `updatedAt`, `updatedBy`, `version`, `hits` (where the search text was found).

`FileDetail` adds `protectedBy` (name of the server that manages the file, or `null`), `foreign` (a version comes from another server or an import), `comment`, `issues`, `rights`, `revisionCount` and `actions`: for each of `read`, `print`, `save`, `checkOut`, `checkIn`, `discard`, `release`, `rollback`, `edit`, `rename`, `move`, `delete` and `retire` either `null` (possible) or the error the action would give.

## 4. Checking out and in

| Request | |
|---|---|
| `POST /files/{id}/checkout` | locks the file for others; again by the same person changes nothing |
| `PUT /files/{id}/working-copy` | stores an intermediate state on the server; only the owner of the lock sees it |
| `POST /files/{id}/checkin?comment=` | with a body: the body becomes the new revision. Without: the working copy, if there is one. Ends the lock |
| `POST /files/{id}/discard` | ends the own lock and drops the working copy |
| `POST /files/{id}/release` | ends the lock of somebody else; right `manage` |
| `POST /files/{id}/rollback` | `{ "revision": "1.0", "comment": null }` copies an older revision to the top |
| `POST /files/bulk` | `{ "action": "checkOut"|"checkIn"|"discard"|"release"|"retire"|"activate", "ids": […], "comment": null }`; `comment` is for `checkIn`, `retire` and `activate` |

## 5. Templates

`GET /files/{id}/template?revision=` describes a template: `labels` (`index`, `name`, `width`, `height`, `dpi`), `inputs` (`name`, `label`, `description`, `type`, `default`, `example`, `required`, `choices`, `choicesOnly`, `maxLength`, `multiline`), `issues`, `dependencies` and `exampleFile`. As for `/content`, `working` stands for the own working copy.

**Example values** come from a file next to the template: `Paket.example.json` with `{ "Name": "value" }` belongs to `Paket.plakette`.

| Request | |
|---|---|
| `GET /files/{id}/preview?revision=&size=&label=&examples=` | PNG with `ETag`. `size` is the longest side in dots; without it the resolution of the label. `examples=true` uses the example values |
| `POST /files/{id}/preview` | `{ "values": { "Name": "value" }, "revision": null, "label": 0, "copy": 0, "size": 800, "printerId": null }` → PNG; wrong values are 422 with `fields["values.<name>"]` |
| `GET /files/{id}/compare?from=&to=&label=&other=` | comparison; without `to` the latest revision. With `other` a second file is compared: `to` then belongs to it, and `from` may be missing |

Numbers, amounts and dates on a label follow the default language of the server, in previews as well as in print.

Comparison: `from`, `to`, `same`, `changes` (`kind` `added`, `removed`, `changed`; `path`, `before`, `after`), `truncated`, `images` (`before`, `after`, `difference` as Base64 PNG, `removed` and `added` as numbers of dots, `width`, `height`) and `imageProblem`, if there is no image. In the difference, red dots are missing afterwards and green ones are new.

**What a template may reach.** Images, linked files and file-based tables work only with paths relative to the template and only inside the library, with the rights of the caller. Databases work only through data connections that are set up on the server. Everything else is refused when storing the file: 422 `library.templateBlocked` with the reasons in `fields.template`.

## 6. Several files and folders

`POST /move`, `POST /copy`, `POST /delete` and `POST /downloads` take `{ "fileIds": […], "folderIds": […], "targetFolderId": null }` (`null` = top level). The first three answer with one result per entry; moving and copying add `newId` and the `name` that was used if the old one was taken. Where approval workflows apply, moving and copying follow the rules in [api-approval.md](api-approval.md#5-folders). `POST /downloads` answers with a ZIP file of the latest revisions the caller may read.

`POST /export` writes an archive with versions and properties, see [api-exchange.md](api-exchange.md#5-archive-and-import--libraryimport).

## 7. Recycle bin

| Request | Permission |
|---|---|
| `GET /trash` | `library.trashView`; filters and sort fields `name`, `kind`, `deletedAt`, `path` |
| `POST /trash/restore` `{ "ids": […], "targetFolderId": "…" }` | `library.trashRestore`; the target is needed when `originMissing` is `true` |
| `POST /trash/purge` `{ "ids": […] }` | `library.trashPurge` |
| `POST /trash/empty` → `{ "count": 12 }` | `library.trashPurge` |

Entry: `id`, `kind` (`file`, `folder`), `itemId`, `name`, `path`, `folderId`, `originMissing`, `fileCount`, `deletedAt`, `deletedBy`, `purgeAt`. Callers see only entries from folders they may see.

## 8. Rules and storage

- `GET /info` → `versioning`, `numbering`, `commentRequired`, `maxFileBytes`, `extensions`, `trashDays`, `fontFolderId`.
- `GET /tags` → tags in use with their number.
- `GET /fonts` → `folderId`, `folderPath`, `folderMissing`, `files`, `families`, `substitutions`.
- `GET /usage` (permission `operations.storage`) → `files`, `revisions`, `latestBytes`, `revisionBytes`, `trashFiles`, `trashBytes`, `storedObjects`, `storedBytes`.

More about storage and removing old drafts: [api-exchange.md](api-exchange.md#6-storage--operationsstorage).

The settings are `library.general` and `library.fonts`, see `GET /settings`.

## 9. Changes

`GET /changes?since=&limit=200` tells programs what happened since the last time, without reading the whole library again.

1. `GET /changes` without `since` → `{ "items": [], "next": "…", "more": false }`. Keep `next`.
2. Read what you need.
3. `GET /changes?since=<next>` → changes, oldest first, and the new `next`. If `more` is `true`, ask again at once.

A change: `number`, `at`, `kind` (`file`, `folder`), `id`, `folderId`, `name`, `change`, `by`, `available`. `change` has the values of the live topic, and also `approval` and `withdrawn`; treat values you do not know as “something changed”. `available: false` means that the caller cannot see the object any more. Moved objects appear at the old and at the new place, each for those who may see them there: whoever saw a folder only at its old place gets `moved` with the old `folderId` and name and `available: false`. What happens to a folder affects everything below it. Changes to drafts are reported only to those who may see drafts.

Changes are kept for 30 days. If `since` is older, or the database was restored in between, the answer is 410 `library.changesGone` (SET-2024): start again with step 1.

## 10. Report

`POST /report?format=json|xml|csv` `{ "fileIds": […], "folderIds": […], "revision": null, "previews": false }` describes templates: size, texts with font, barcodes, images, variables, revision, comment, steps of the approval and templates in the report with exactly the same layout (`sameAs`). `folderIds` includes subfolders, `root` is the whole library. `revision` works for a single file. CSV has one row per label. At most 5000 templates, 200 with previews.
