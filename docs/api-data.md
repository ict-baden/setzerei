# API: variables, data connections, replacements

Conventions (errors, lists, versions, bulk actions) as in [api-foundation.md](api-foundation.md#1-conventions). What the parts are for: [data-connections.md](data-connections.md).

## Variables – `variables.view` to read, `variables.manage` to write

- `GET /variables` – filter/sort fields: `name`, `kind`, `value`, `description`, `exhausted`, `valueChangedAt`, `updatedAt`, `createdAt`.

  Item: `{ "id", "name", "description", "kind": "value"|"counter", "value", "output", "prefix", "suffix", "minimum", "maximum", "allowed", "customCharacters", "padding", "padCharacter", "fixedLength", "length", "mode", "step", "repeatEach", "repeatState", "rolloverAtLimits", "resetValue", "dateReset": { "kind", "day", "time" }|null, "lastTime", "exhausted", "remaining", "valueChangedAt", "valueChangedBy", …, "version" }`. `output` is the value as printed next, `remaining` the numbers left, `null` if unlimited. An `exhausted` counter keeps its last number in `value`.
- `POST /variables`, `GET|PATCH|DELETE /variables/{id}`. `version` counts changes of the rules, not of the value: numbers taken meanwhile do not disturb somebody who edits the rules.
- `PUT /variables/{id}/value` `{ "value", "expected"? }`. With `expected` the change is refused if the value is no longer that: 409 `variables.valueChanged`.
- `GET /variables/{id}/values` – history: `{ "id", "changedAt", "changedBy", "change": "created"|"set"|"reserved"|"drawn"|"rules"|"imported", "oldValue", "newValue", "amount" }`.
- `POST /variables/draw` `{ "variables": ["name or id"], "count": 25, "values": true }` → `{ "items": [ { "id", "name", "before": {…}, "after": {…}, "values": ["000124", …] } ] }`. `before` and `after` have the form of the file of Plakette: `"repeatState": -1` means that the number in `value` is used up and none follows. At most 100 variables; 10,000 values in one answer, 100,000 numbers with `"values": false`. All variables advance together or none. Not repeatable: every call takes new numbers. Needs `variables.manage`, `print.submit` or `client.print`. 409 `variables.counterExhausted`, `variables.counterTooShort`.
- `GET /variables/export?id=…` → file of Plakette, all without `id`. `POST /variables/import?preview=true&overwrite=false&keepValues=true` with the file as body → `{ "items": [ { "name", "action", "oldValue", "newValue", "errors" } ] }`, `action`: `create`, `update`, `unchanged`, `skip`, `invalid`. Nothing is stored with `preview=true`, which is the default.
- `POST /variables/bulk` `{ "action": "delete", "ids" }`.
- `POST /variables/usage` `{ "ids" }` → what uses them, see [below](#used-in).

## Data connections – `variables.view` to read, `variables.connections` to write, test and see data

- `GET /connections/kinds` → `{ "items": [ { "kind", "source": "server"|"dsn"|"file", "defaultPort", "logins": ["password", "integrated", "none"] } ] }`.
- `GET /connections`, `POST /connections`, `GET|PATCH|DELETE /connections/{id}`. Item: `{ "id", "name", "description", "kind", "enabled", "allowQueries", "allowUnencrypted", "timeoutSeconds", "textFile": { "encoding", "delimiter", "qualifier", "headerRow", "startRow" }|null, "environments", "activeEnvironment", "target", "targets", "lastCheck": { "at", "ok", "error" }|null, …, "version" }`. `targets` only in the single item and only with `variables.connections`.
- A target: `{ "environment": "default"|"production"|"test"|"development"|"other", "server", "port", "database", "dsn", "file", "authentication", "userName", "password", "parameters": {} }`. `file` is the path or id of a file in the library. `password` is never returned (`hasPassword`); leaving it out keeps it as long as server, port, data source and user name stay the same. `targets` always replaces the whole list.
- `POST /connections/test` `{ "id"?, "connection"?, "environment"? }` → `{ "ok", "milliseconds", "tables", "error" }`, 200 even if the connection fails. Works with unsaved entries.
- `GET /connections/{id}/tables`, `/columns?table=`, `/sample?table=&limit=20` (at most 100 rows).
- `POST /connections/usage` as for variables.

## Replacements – `variables.view` to read, `variables.replacements` to write

- `GET /replacements`, `POST /replacements`, `GET|PATCH|DELETE /replacements/{id}`. Item: `{ "id", "name", "description", "purpose": "values"|"connections", "match": "whole"|"part", "ignoreCase", "enabled", "entryCount", "entries": [ { "id", "label", "search", "replacement" } ], …, "version" }`. For `connections` the texts are secret: `search` and `replacement` are `null` in answers; an entry sent with its `id` and without a text keeps the stored one.
- `POST /replacements/usage` as for variables.
- `POST /replacements/{id}/test` `{ "value" }` → `{ "input", "output", "changed" }`.

## Used in

`POST …/usage` exists for variables, data connections, replacements, [printers](api-printers.md) and [files and folders](api-library.md). It answers the same way everywhere:

```json
{ "total": 3, "files": [ { "id", "name", "path" } ],
  "places": [ { "kind": "webApp"|"station"|"automation"|"connection"|"syncSource"|"syncPartner", "id", "name", "via": "direct"|"name"|"group"|"template" } ] }
```

- `total` counts everything. `files` and `places` name only what the caller may see, so there can be fewer.
- `via` says how something is used: `direct` was picked and survives renaming; `name` is a name or path typed into an automation, which no longer fits after renaming or moving; `group` means a whole folder or printer group; `template` means through a template.
- Names that come from the data at run time (`{Printer}`) cannot be found in advance.
