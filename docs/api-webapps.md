# API: web apps and stations

A web app is a small print page for operators: which templates, which printers, which fields. An administrator puts it together as a draft and publishes it; operators only see what is published. A **station** is a shared device, for example a tablet at the packing table, where people sign in with a short code or a badge.

Conventions (errors, lists, versions, bulk actions) as in [api-foundation.md](api-foundation.md#1-conventions). Changing calls need the version of the entry (`If-Match` or `version`).

## Who may do what

- Whoever is a **member** of a web app, as a person or through a group or role, may print with it. No further right is needed: templates, printers and data come from the web app, not from the rights of the person. The person cannot open the library, the printers or anything else through it.
- The server checks template, printer, values, records and quantity of every request against the published state. The page only shows what is allowed; it decides nothing.
- Whoever publishes can only pass on what they may use themselves: templates (`print`, with drafts also `readDrafts`), printers (`print`) and data connections (`variables.connections`). Otherwise 403 `webapps.cannotShare`.
- Images, fonts and data files a template takes from other folders are shared by folder: publishing includes the folders the publisher may read. The setup page warns (`webapps.hint.assetFolder`) if the author of the template may not read such a folder himself. If a later version of the template refers to **another** folder, it is included only if both the publisher and the author of that version may read it (recorded in the audit log as `webApp.assetsAdded`); versions fetched from another server have no author here. Otherwise printing fails with `library.issue.fileMissing` until somebody publishes the web app again.
- Whoever changes a web app or its members so that operators see **more data** than before needs `variables.connections`: another table, more columns, a filter removed or changed, or values of members for the fields that decide which rows they see. Otherwise 403 `webapps.cannotWidenData` (SET-5012).
- All jobs go through the same queue as every other job. The history shows the web app as source, the person as owner and the station as computer.

## Web apps – `webapps.view` to read, `webapps.manage` to write

- `GET /webapps` – filter/sort fields `name`, `state`, `updatedAt`, `publishedAt`. Item: `{ "id", "name", "description", "state": "draft"|"active"|"withdrawn", "changed", "members": 3, "broken", "updatedAt", "updatedBy", "publishedAt", "publishedBy", "publishedNumber", "version" }`. `changed`: the draft differs from the published state. `broken`: a template or folder is gone.
- `POST /webapps` `{ "name", "description"?, "draft"? }` → 201. `GET /webapps/{id}` → plus `draft`, `published`, `memberList`, `references` (names of all ids in the draft: `{ "kind", "name", "usable" }`) and `hints` (`{ "severity": "error"|"warning", "field", "text": { "key", "args" } }`; errors prevent publishing).
- `PATCH /webapps/{id}` changes name, description or the whole `draft`; `DELETE /webapps/{id}`.
- `POST /webapps/{id}/publish` makes the draft effective, `/withdraw` takes the web app away at once, `/resume` offers the last published state again, `/duplicate` `{ "name" }` copies it with its members as a draft.
- `POST /webapps/bulk` `{ "action": "withdraw"|"resume"|"delete", "ids" }`.
- `POST /webapps/variables` `{ "sources", "drafts" }` and `GET /webapps/{id}/variables` → `{ "items": [ { "name", "label", "type", "required", "default", "choices", "choicesOnly", "maxLength", "templates" } ], "templates", "unreadable", "more" }`: the fields the templates ask for. At most 40 templates are read.
- `POST /webapps/data-check` `{ "connectionId", "table", "column", "columns", "within": [ "Einheit" ] }` → `{ "ambiguous": [ "4711" ], "more" }`: values of a column that belong to several different rows. With `within`, only rows with the same content in these columns count, as with a filter on them. A scan cannot choose between them; the setup page warns about it.

### The definition

```json
{ "sources": [ { "kind": "file"|"folder", "id", "subfolders": true } ], "drafts": false,
  "printers": { "mode": "list"|"own"|"station", "printerIds": [], "groupIds": [], "defaultId": null },
  "fields": [ { "name": "Artikel", "label": null, "help": null, "mode": "ask"|"readOnly"|"hidden", "required": false, "value": null, "choices": [],
                "lookup": { "connectionId", "table", "column", "labelColumn", "filters": [ { "column", "field" } | { "column", "value" } ], "fill": [ { "column", "field" } ], "strict": true } } ],
  "records": { "connectionId", "table", "keyColumn", "columns": [], "fields": [ { "column", "field" } ], "filters": [ { "column", "field" } | { "column", "value" } ], "quantityColumn" },
  "options": { "askQuantity": true, "quantity": 1, "maxLabels": 500, "askCopies": false, "showOtherFields": true, "preview": true, "reprint": false,
               "recordValues": true, "printAfterLastField": false, "printCode": null, "afterPrint": "keep"|"clear"|"choose" },
  "networks": null }
```

- `sources`: single templates and whole folders, including templates added later. `drafts` prints the latest revision even if it is not approved; in folders with approval only if the setting `approval.general` allows printing drafts.
- `printers.mode`: `list` = these printers and groups; `own` = all printers the person may print on; `station` = the printers of the station, elsewhere the list.
- `fields`: the order is the order of the form. `value` is the start value of an input field and the fixed value otherwise. `lookup.filters` narrows the list by the value of another field or by a fixed value, `lookup.fill` fills other fields from the chosen row, `strict` accepts only values of the list, in the spelling of the list. The server looks the value up again when printing and fills hidden and locked fields itself.
- `records`: the operator picks rows of a table and prints one job for them. `fields` says which column fills which field. `filters` as with lookups. If a member has a locked value for a field that a column fills, only rows with this value exist for that member.
- A filter whose value should be fixed but is missing (hidden or locked field without a value, field not in the template) matches **nothing**. Only an input field the operator sees and has not filled in yet leaves the list complete: it narrows the list for convenience and is no protection. To keep rows away from operators use a fixed value, a hidden field or a locked value of the member. A locked value does not limit a lookup by itself; use a filter with that field.
- `askQuantity: false`: nobody chooses the number of labels. It is `quantity`, or for records the `quantityColumn`; numbers sent by a client are ignored.
- `recordValues: false` keeps the values of the labels out of the history. Switching it off and on again is recorded in the audit log.
- `printCode`: a barcode that works like the print button. `printAfterLastField` prints as soon as the last field is filled.
- `networks`: only from these networks; `null` = from everywhere.

### Members

- `PUT /webapps/{id}/members` `{ "members": [ { "kind": "user"|"group"|"role", "id", "printerIds": [], "values": [ { "name", "value", "locked" } ] } ], "confirmed"?, "notify"? }` replaces the list, effective at once. `printerIds` replaces the printers of the web app for this entry, `values` its start values. Persons take precedence over groups, groups over roles; within a kind the upper entry wins.
- If 20 or more people get access at once, the answer is 409 `webapps.confirmMany` (`args.count`) until `confirmed` is `true`. `notify` sends a mail to those who are new, if a mail server is set up.
- `GET /webapps/{id}/effective/{userId}` → `{ "allowed", "through", "printers", "values": [ { "name", "value", "locked", "from", "overruled" } ] }`: what applies to a person and why.
- `GET /webapps/assignments/{kind}/{memberId}` and `PUT` `{ "appIds", "confirmed"? }`: the same seen from a user, group or role.
- `GET /webapps/roles` → roles to choose from.
- `GET /webapps/members/export?language=de` → CSV with the columns web app, kind, member, printers. `POST /webapps/members/import/preview` `{ "text" }` → what each line would do, `POST /webapps/members/import` `{ "text", "confirmed"? }` does it. The import adds and changes and never removes anybody; at most 5000 lines.

## Using web apps – for members

- `GET /webapps/run` → `{ "apps": [ { "id", "name", "description" } ], "station": { "name", "idleSeconds", "signOutAfterPrint" }|null }`
- `GET /webapps/run/{id}?q=` → options, `templates` (recently used first, at most 500) and `blocked`: templates chosen for this web app that cannot be printed now, `{ "name", "reason": { "code", "key", "args" } }`, for example not approved (SET-2502), withdrawn (SET-2503) or retired (SET-2003). Templates of a folder that are still in work are simply missing.
- `GET /webapps/run/{id}/form?template=` → size, `fields`, `records`, `printers` with their state, `printerId` (preselected). Hidden fields and data connections are not named.
- `POST /webapps/run/{id}/lookup` `{ "template", "field", "search"?, "exact"?, "values", "rows"? }` → `{ "items": [ { "value", "label", "fill", "row" } ], "more", "filterMissing" }` (at most 50). `exact` finds only the whole value, no matter how many others contain it. `filterMissing`: the list is empty because a value it is filtered by is missing.
- `POST /webapps/run/{id}/records` `{ "template", "search"?, "exact"?, "values" }` → `{ "columns", "items": [ { "key", "cells", "quantity" } ], "more", "filterMissing" }` (at most 200). `exact` compares the key and the shown columns.
- `POST /webapps/run/{id}/preview` (field errors instead of an image if a value of a lookup cannot be resolved) and `GET /webapps/run/{id}/image?template=` → PNG.
- `POST /webapps/run/{id}/print?wait=20` `{ "template", "printer", "values", "records": [ { "key", "quantity" } ]?, "quantity"?, "copies"? }` → 201 `{ "id", "state", "template", "templateId", "printer", "labels", "createdAt", "error", "canReprint" }`. An `Idempotency-Key` prevents double prints as in [print-api.md](print-api.md).
  - Fields that a chosen row fills belong into `values` only if somebody changed them afterwards; otherwise the server takes them from the row.
  - `"rows": { "Artikel": "<row>" }` says which row was chosen, with `row` from the lookup. It is needed if a value is in several different rows: without it the field error is `webapps.valueAmbiguous`, and `webapps.choiceChanged` if the row has changed since. Nothing is printed in either case. The same goes for `lookup`, `records` and `preview`.
- `GET /webapps/run/{id}/jobs` (own jobs of the last 24 hours; with `?key=` only the one accepted with this `Idempotency-Key`, to find out after a broken connection whether a print arrived), `GET …/jobs/{jobId}?wait=20`, `POST …/jobs/{jobId}/reprint` `{ "printer"?, "reason"? }` if the web app allows it.

The page has a stable address: `#/drucken/<app>/<template>?Artikel=FM-10042`. Values in the address fill input fields and the fields that belong to them; locked fields stay as they are.

## Stations – `webapps.stations`

- `GET|POST /webapps/stations`, `GET|PATCH|DELETE /webapps/stations/{id}`: `{ "name", "description", "enabled", "printerIds", "appIds": null, "codeSignIn", "passwordSignIn", "managementSignIn", "idleSeconds": 30–3600, "signOutAfterPrint" }`. When reading also `lockedUntil`.
- `POST /webapps/stations/{id}/unlock` allows short codes and badges again after too many wrong ones.
- `POST /webapps/stations/{id}/pairing` → `{ "code", "expiresAt" }`, valid once for ten minutes. Entered on the device under `#/arbeitsplatz`, it turns this browser into the station. `DELETE …/pairing` disconnects it and signs out whoever is there.
- `GET /webapps/codes/{userId}` lists short code and badges without their values, `POST …/code` → `{ "code" }` (shown once), `POST …/badges` `{ "value", "label"? }` (6 to 200 characters, at most 5), `DELETE …/{id}`. Changing them needs at least the rights of that person. `GET|POST /webapps/my-code` for oneself.
- Signing in on the device: `GET /webapps/station`, `POST /webapps/station/pair` `{ "code" }`, `POST /webapps/station/session` `{ "code" }` or `{ "userName", "password", "provider"? }`.

Security of the short codes:

- They only work on a paired device, never elsewhere. The device is known by a key in an `HttpOnly` cookie; the database keeps only its hash.
- The server rolls the codes (6 digits by default, setting `webapps.station`). The database keeps an HMAC with the master key, not the code.
- After 5 wrong attempts within 15 minutes, or 50 a day, the station refuses short codes and badges with 429 `webapps.codesLocked` (SET-5025) and says until when. Attempts during the lock are not checked and do not count. Name and password keep working, and other stations are not affected. The lock is in the database, so it holds for every server and after a restart.
- A badge must not look like a short code: a value with exactly the number of digits of short codes is refused. After 10 refused badges within 15 minutes a person can add no more for a while, so that adding badges cannot be used to find out codes.
- The session is **limited**: it reaches only `/webapps/run`, `GET /me` and signing out, carries no permissions, and ends after the time of the station, when the station is disconnected, or when the code is replaced. Every other call answers 403 `security.limitedSession` (SET-1061).
- **Signing in to the administration** at a station gives a session with all rights of the person. It ends after the idle time of the station, too, not after the one from the settings, and when the station is deleted or disconnected. `managementSignIn: false` switches it off; `POST /session` and external providers then answer 403 `webapps.methodOff` (SET-5024) on this device.

## Handing over from another program – `webapps.handOver`

`POST /webapps/hand-over` `{ "user": "lena", "appId" }` → `{ "path": "/#/drucken/<app>?link=<key>", "expiresAt" }`. The other program opens this address in the browser of the person. The link works once, for 60 seconds, and starts a limited session for this web app only. More values can be appended to the address (`&Artikel=FM-10042`). Give the permission only to an API client of a program that has signed its users in itself: it can act as any member of a web app.

## Events and audit log

Topics `webapps` (`webapps.view`) and `webapps.stations` (`webapps.stations`): `{ "id", "change" }`.

Audit actions: `webApp.created|updated|published|withdrawn|resumed|deleted|membersChanged|handedOver`, `station.created|updated|deleted|pairingStarted|paired|unpaired|unlocked|signInFailed`, `code.created|deleted`.
