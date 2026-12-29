# History, reports and alerts API

Print history, events, reports, overview, retention, mail and alerts. The conventions of [api-foundation.md](api-foundation.md) apply: lists, versions, errors, bulk actions. The machine-readable form is generated at `/api/v1/openapi.json`.

## 1. Print history

Permission `history.viewOwn` shows the own jobs, `history.viewAll` all jobs in printer groups the caller may see. `history.viewValues` adds the printed values.

- `GET /history/jobs` – list, newest first. Filters: `createdAt`, `changedAt`, `finishedAt`, `state`, `group` (`open`, `running`, `good`, `bad`, `canceled`), `name`, `printer`, `printerName`, `printerGroup`, `template`, `templateName`, `revision`, `labels`, `errors`, `person`, `personName`, `computer`, `source`, `origin`, `error`, `material`, `reprintOf`, `inspection`, `reported`, `archive`, `metadata` (`name=value`) and `value` (text in the printed values, needs `history.viewValues`). `q` searches names, printer, template, computer and, with the permission, values.
- `GET /history/jobs/facets/{field}` – values that occur in the filtered list, most frequent first, for `printer`, `template`, `computer`, `origin`, `material`, `error`, `source`.
- `GET /history/jobs/{id}` – job, state changes, events, reprints. `values` says whether printed values exist: `none`, `stored`, `notRecorded`, `removed` (retention period is over), `hidden` (permission missing).
- `GET /history/jobs/{id}/labels?first=1&count=50` – labels with quantity, values and inspection result. A value that is not recorded is `null`.
- `GET /history/jobs/{id}/labels/{number}/preview?size=800` – PNG drawn from the template revision and the stored values; 409 `history.noPreview` if one of them is gone.
- `GET /history/jobs/export?format=csv|jsonl&language=de` – permission `history.export`; the filters of the list apply. CSV headers are translated, and values that a spreadsheet would run as a formula get a leading apostrophe.
- `POST /history/jobs/{id}/inspections` `{ "items": [ { "label": 1, "passed": true, "grade": "A", "note": null } ] }` – permission `client.connect`. A repeated report replaces the former one.

If names are hidden by the settings, `createdBy` and `onBehalfOf` are `null` and `personHidden` is `true`. Search, filters and exports then do not reveal them either.

## 2. Events

Permission `history.viewAlerts`. An event has a `type` with the text `event.<type>`, a `severity` (`info`, `warning`, `error`, `critical`) and a `status`: `closed` (nothing to do), `open`, `resolved`.

- `GET /history/events`, `/history/events/facets/{field}`, `/history/events/export` – as above. Filters: `at`, `severity`, `status`, `type`, `source`, `printer`, `file`, `computer`, `origin`, `error`, `person`, `job`, `archive`.
- `GET /history/events/{id}` – with `parents` (what led to it), `children` and the print job.
- `POST /history/events/{id}/resolve` `{ "comment": "…" }` and `POST /history/events/resolve` `{ "ids": [], "comment": "…" }` – needs `operations.alerts` or the right `control` for the printer. Events about a lasting state, such as an offline printer, resolve themselves when the state ends.
- `GET /history/activities` – print jobs, events and audit entries in one timeline. Each kind appears only if the caller may see its own list. Filters: `kind` (`job`, `event`, `audit`), `at`, `severity`, `person`, `printer`, `computer`.

## 3. Reports of other programs

`POST /history/reports` – permission `client.connect`, for jobs also `client.print`. For programs that print on their own. At most 200 items per request; the answer has one result per item in the same order.

```json
{ "items": [
  { "job": { "id": "line4-000123", "state": "sent", "at": "2026-12-23T09:15:00Z", "printer": "Packing 1", "template": "Shipping.plakette",
             "labels": 3, "computer": "PC-7", "metadata": { "order": "4711" }, "material": { "widthMm": 100, "heightMm": 150 },
             "items": [ { "quantity": 3, "values": { "article": "A-100" } } ], "hiddenFields": [ "pin" ] } },
  { "event": { "id": "line4-e17", "severity": "warning", "message": "Ribbon nearly empty", "job": "line4-000123" } } ] }
```

The program chooses the ids. Repeating a report changes nothing, and states may arrive out of order: the newest `at` wins. A job appears in the history as soon as its printer is known.

## 4. Saved views

`GET /history/views?list=history.jobs`, `POST /history/views`, `PUT` and `DELETE /history/views/{id}`. Lists: `history.jobs`, `history.events`, `reports`. A view stores the query of the list and the visible columns, never data. Sharing needs `history.viewAll`, `operations.alerts` or `reports.manage`, depending on the list.

## 5. Reports and overview

`GET /reports?by=template&from=2026-12-01&to=2026-12-23&compare=previous` – permission `reports.view`.

- `by`: `template`, `printer`, `printerGroup`, `person`, `source`, `origin`, `computer`, `material`, `error`. `person` has to be allowed in the settings and needs the right to see names.
- `compare`: `none`, `previous` (the period of the same length before it; whole months are compared with whole months), `lastYear`.
- `filter.<dimension>=` narrows the report. `total` covers all rows, `rows` at most 1000. `timeline` holds days, weeks or months, depending on the length of the period.
- `GET /reports/export?format=csv|json&detail=printer` – permission `history.export`; `detail` splits every row by a second dimension.
- `GET /reports/printers?days=90` → for every visible printer the last job (`last`: when, person, computer, source, template), `labels` and `jobs` within the days, `unused`, and `atComputer` and `site` if the printer hangs on a computer with an agent the caller may see. `GET /reports/printers/export?format=csv|xlsx|jsonl` – permission `history.export`.

`GET /overview/today`, `/days?count=14`, `/printers`, `/queues`, `/computers` – permission `overview.view`; numbers of visible printer groups only.

## 6. Retention and archive

Permission `operations.archive`. The periods are the settings section `history.retention`. Its field `archiveFolder` also needs `operations.settings`, because the server writes the whole history there.

- `POST /history/retention/preview` `{ "value": { … }|null }` – number of entries, the oldest one and how many the given periods would remove.
- `GET /history/archives`, `GET /history/archives/{id}`
- `POST /history/archives/run` – applies the periods now instead of at night; 202.
- `POST /history/archives/{id}/load` and `/unload` – brings the entries back into the history or removes them again; 202, runs in the background, progress in `loaded`.
- `POST /history/archives/{id}/verify` – 204, or 409 `history.archive.fileDamaged`.
- `GET /history/archives/{id}/file` – SQLite file; also needs `history.export`, `history.viewAll` and `history.viewValues`.
- `DELETE /history/archives/{id}` – deletes the file for good.

## 7. Mail

Settings section `operations.mail`. Permission `operations.mail`.

- `POST /mails/test` – sends at once with the given values, saved or not. Without `password` the stored one is used, but only for the stored server and user name. Errors name the stage: SET-7101 to SET-7107.
- `GET /mails` – one entry per recipient: `status` `pending`, `sent`, `failed`, `notDelivered`, attempts, next attempt and reason.
- `POST /mails/{id}/retry`

Failed deliveries are repeated after 1, 5 and 15 minutes, 1, 3, 6, 12 and 24 hours. An address the server refuses for good is not tried again.

## 8. Alerts

Permission `operations.alertsView` to see rules, `operations.alerts` to change them, `history.viewAlerts` for the alerts that were sent.

- `GET|POST /alert-rules`, `GET|PUT|DELETE /alert-rules/{id}`, `POST /alert-rules/bulk` (`enable`, `disable`, `delete`), `POST /alert-rules/{id}/test`, `GET /alert-rules/options` (known types and sources, placeholders and standard texts, whether a mail server is set up, printers and printer groups the caller may see)
- `GET /alerts`, `/alerts/{id}`, `/alerts/export`

```json
{ "name": "Hall 1", "enabled": true, "definition": {
    "events": { "minSeverity": "error", "types": [], "sources": [] }, "printerDownMinutes": 10, "queueMinutes": 30, "taskFailed": false, "storageBelowGigabytes": null,
    "printerIds": [], "printerGroupIds": ["…"], "computers": [],
    "recipients": [ { "userId": "…" }, { "groupId": "…" }, { "roleId": "…" }, { "address": "service@example.com" } ], "webhookIds": [],
    "subject": null, "body": null, "senderName": null, "cooldownMinutes": 15, "recovery": true } }
```

Any trigger is enough; all limits have to match. Without `subject` and `body` every recipient gets the standard text in their language. After an alert the same cause (rule, type, printer, template) stays quiet for `cooldownMinutes`; the next alert says how often it happened meanwhile. A stopped printer, a stuck queue and low storage are reported once until they are over.

### Webhooks

`GET|POST /webhooks`, `PUT|DELETE /webhooks/{id}`, `POST /webhooks/{id}/secret`. The secret is shown only when it is created. Setzerei sends to registered targets only and does not follow redirects. A target may be in your own network, see [installation.md](installation.md#connections-the-server-opens).

```
POST /your/path
Content-Type: application/json
X-Setzerei-Delivery: 0194…              same id for every attempt of one delivery
X-Setzerei-Signature: t=1766481300,v1=5f0c…

{ "id": "…", "kind": "alert|recovery|test", "rule": { "id", "name" }, "server": "…", "environment": { "kind", "name", "color" }, "at": "…", "cause": "event|printerDown|queue|task|storage",
  "severity": "error", "type": "printer.offline", "source": "printers", "message": "…", "detail": null, "error": { "code", "key", "args" },
  "printer": { "id", "name" }, "template": null, "job": null, "computer": null, "suppressed": 0, "event": "…", "link": "…" }
```

`v1` is the hexadecimal HMAC-SHA256 of `t + "." + body` with the secret. Compare it in constant time and reject a `t` that is more than five minutes away. Every answer with 2xx counts as delivered, 410 ends the attempts, everything else is repeated like a mail.
