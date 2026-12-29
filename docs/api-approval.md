# Approval API

Workflows, their folders, open approvals, decisions and signatures. The conventions of [api-foundation.md](api-foundation.md) apply: lists, versions, errors, bulk answers. Base path `/api/v1/approval`. The machine-readable form is generated at `/api/v1/openapi.json`.

The live topic `approval` announces changes. Treat it as “something changed” and read again.

## 1. How it works

- A **workflow** has steps and transitions. Every step has a meaning (`status`): `inWork` (the file can be changed, not printed), `locked` (neither changed nor printed) or `published` (this revision is printed). Every new revision starts in the `initial` step.
- A **folder** inherits the workflow of the folder above, has one of its own or explicitly none. Without a workflow a revision can be printed as soon as it is stored.
- **One approved revision.** Editing an approved file creates a draft; the approved revision stays printable until the next one replaces it. Reaching a `published` step gives the revision the next main number (`1.3` → `2.0`).
- **Nothing else is printed**, on no way: print page, print API, PDF, reprint and stored printer data. Naming a draft by its number does not help. A waiting job whose approval is withdrawn is held. The setting `approval.general.draftPrints` lets people with `readDrafts` print the latest draft for a trial.
- **Transitions** belong to roles, and the caller also needs `readDrafts` in the folder. Administrators may use every transition, but the four-eyes rule applies to them too.
- **Four-eyes rule** (`otherPerson`): `wholeRun` (default) excludes everybody who took part since the last approval, including those who stored a draft; `lastChange` only the author and whoever made the last change; `none` nobody.

## 2. Open approvals

| Request | |
|---|---|
| `GET /summary` | `{ "mine", "drafts", "scheduled", "open", "oldestSince" }`. Permission `approval.view` |
| `GET /tasks?view=mine` | list of `Task`; `view` is `mine` (the caller can decide), `drafts` (own drafts), `scheduled` or `open` (everything the caller may see). Permission `approval.view` |
| `GET /files/{id}` | `{ "fileId", "name", "path", "kind", "required", "draft", "released", "history" }`; `draft` is the latest revision while it is not approved, `released` the approved one |
| `GET /revisions/{revisionId}/files` | images and data the revision takes from the library, see [Images and data](#images-and-data) |

Both `draft` and `released` contain `revisionId`, `revision`, `workflow`, `steps`, `step`, `since`, `changedBy`, `comment`, `author`, `next` (people who can go on), `schedules` and `transitions`; `workflow` is `{ "id", "name", "nameKey", "version" }`:

```json
{ "to": "01a2…", "name": "Approve", "nameKey": "approval.builtIn.go.released", "step": { "id": "01a2…", "name": "Approved", "nameKey": "…", "status": "published" },
  "commentRequired": false, "signature": true, "meaning": null, "timed": true, "notify": "next", "recipientsOpen": false, "refusal": null, "follow": [] }
```

`refusal` is `null` or the error the caller would get. `nameKey` is set while a built-in name is unchanged; its text is in `/i18n`. A `Task` lists the transitions the caller may use in `transitions` and the others, with `refusal`, in `refused`. An entry of `history` that the server canceled by itself carries the text key of the `reason`.

### Images and data

An approval covers the files a template takes from the library by a fixed path (`../Images/Logo.png`, CSV files). Their versions are recorded when the revision is approved, for a planned approval when it is planned, and preview and print of the approved revision use exactly these. Replacing a file later changes nothing until the template is approved again: `POST /library/files/{id}/rollback` with the approved revision creates a new draft with the same content. The caller still needs the right to see the file, and it must still exist. A file that was missing at approval is printed later only if its own folder has a workflow.

```json
{ "fixedAt": "2026-11-02T08:00:00Z", "stamp": "9c1f…",
  "files": [ { "path": "../Images/Logo.png", "fileId": "…", "fixed": "1.0", "current": "1.1", "draft": null, "changed": true, "governed": false } ],
  "valuePaths": [ { "path": "../Images/{Country}.png", "governed": false } ], "connections": [ "Stock" ] }
```

`fixedAt` is `null` while the approval would record `current`. `governed` says whether the folder of the file has a workflow of its own. `valuePaths` and `connections` are not covered: which file or which data is printed is decided at print time.

## 3. Deciding

`POST /changes` moves revisions that are in the same step to another one. The answer is a [bulk result](api-foundation.md#1-conventions) by `revisionId`.

```json
{ "items": [ { "fileId": "…", "revisionId": "…", "stepId": "…" } ], "to": "…", "workflowVersion": 3, "comment": "Checked against the drawing",
  "dueAt": null, "follow": [], "recipients": null, "password": null }
```

- `stepId` is the step the caller saw. If somebody was faster, the item fails with SET-2522 and the others go on.
- `workflowVersion` is `workflow.version` as the caller saw it. It is required when the change is signed. If the workflow has changed since, the answer is 409 SET-2527 and nothing is signed: read again and show the statement that applies now.
- An item can carry `filesStamp`, the `stamp` of the [images and data](#images-and-data) the caller has seen. If one of them has been replaced since, the item fails with SET-2528 instead of approving something nobody has looked at. Without it the approval records what the library holds at that moment.
- `dueAt` plans the change for later; only for transitions with `timed`. `follow` plans what comes after it, for example the withdrawal: `[ { "to": "…", "dueAt": "…" } ]`. `DELETE /schedules/{id}` cancels a planned change and everything planned after it. Planned changes that fell due while the server was down are made up for and marked `late`. A planned withdrawal counts from its minute, even if the server has not carried it out yet.
- A planned approval is carried out only if the person who planned it could still plan it the same way: account active, role, folder right, four-eyes rule, signature under the present statement. Otherwise it is canceled with a `reason` in the history, and the person gets a mail; if the account is locked, whoever is next gets it. Withdrawals and returns always take place.
- `recipients` replaces the recipients of the mail; only for steps with `recipientsOpen`. `GET /recipients?q=` finds users and groups by name. A mail that cannot be sent never stops the change.

### Signature

A step with `signature` needs a fresh sign-in. `GET /me/confirmation` → `{ "method": "password" | "redirect" | "none" }`.

- `password` (own accounts and LDAP): send `password` with the change. Wrong passwords count like failed sign-ins.
- `redirect` (OpenID Connect): open `GET /me/confirmation/start` in a window. The provider asks the person to sign in again; the server then sets a short-lived cookie that is valid for one `POST /changes`. A different person is refused with SET-1047.
- `none`: API clients cannot sign.

One confirmation covers all items of a call; every revision gets a signature of its own with name, time, method, meaning and the SHA-256 of the content. Failed attempts are in the audit log.

## 4. Workflows

| Request | |
|---|---|
| `GET /workflows`, `GET /workflows/{id}` | permission `approval.view`; names are sorted and searched in the language of `Accept-Language` |
| `POST /workflows` | `{ "name", "description", "steps": […], "transitions": […] }` → 201. Permission `approval.manage`, as for all changes |
| `POST /workflows/{id}/copy` | `{ "name" }` → 201 |
| `PATCH /workflows/{id}` | `name`, `description`, or `steps` and `transitions` together; with version |
| `DELETE /workflows/{id}` | 409 SET-2510 while folders or files use it; built-in ones cannot be deleted (SET-2512) |
| `GET /roles` | roles for transitions with the number of members |

A step: `{ "id", "name", "status", "initial", "signature", "meaning", "notify": "none"|"next"|"list", "recipients": [ { "userId" | "groupId" | "roleId" | "address" } ], "recipientsOpen" }`. A transition: `{ "id", "from", "to", "name", "roleIds", "timed", "otherPerson": "none"|"lastChange"|"wholeRun", "commentRequired" }`. New steps get any `id`, to which transitions of the same request refer.

**Running approvals** follow a changed workflow. If a step is removed while files are in it, the answer is 409 SET-2511 until `replacements` says where they go: `{ "oldStep": "newStep" }`. Planned changes whose transition disappears, and planned approvals the new rules no longer allow, are canceled, noted in the history and reported by mail.

## 5. Folders

| Request | |
|---|---|
| `GET /folders/{id}` | `{ "mode": "inherit"|"none"|"own", "workflow", "inherited", "inheritedFrom", "enabled", "canChange", "choices" }`; `root` is the library itself |
| `POST /folders/{id}/impact` | body as below → `{ "folders", "files", "released", "drafts" }` that would be affected; changes nothing |
| `PUT /folders/{id}` | `{ "mode": "own", "workflowId": "…", "existing": "keep"|"restart", "comment": null }`; folder right `manage` |

`existing: "keep"` accepts what is approved or printable today as approved; `restart` sends every file to the first step, and nobody prints them until they are approved.

**Moving files.** An approval does not get lost and cannot be avoided by moving. A draft leaves a folder with a workflow for one without only through somebody with `manage` in the old folder (SET-2530). An approved file enters a folder with another workflow only through somebody with `manage` there (SET-2531). Between folders with the same workflow the step stays. A folder that has, itself or in a subfolder, a setting other than the workflow at the target enters it only through somebody with `manage` there (SET-2532), even if it is empty.

**Copying.** Copies start as drafts where a workflow applies. Folders take their own setting along; below a workflow a different one is kept only if the caller has `manage` there, otherwise the copy inherits. A draft is copied into a folder without a workflow only by somebody with `manage` in its present folder (SET-2533); a folder with such a draft is not copied at all.

## 6. Printing without a connection

`GET /offline?limit=500&cursor=` (permission `client.print`) → `{ "enabled", "items": [ { "fileId", "path", "revisionId", "revision", "contentSha256", "validUntil" } ], "next" }`: the approved templates a workstation may keep. `validUntil` follows from the setting `approval.offline.days` (1 to 30, default 1) and ends earlier if a withdrawal is planned. With `"enabled": false` the workstation deletes what it has kept.

## 7. Settings

| Section | |
|---|---|
| `approval.general` | `enabled`: off means that everything new can be printed at once; what has been started can be finished. `draftPrints`: trial prints of drafts |
| `approval.offline` | `enabled`, `days` |
