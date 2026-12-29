# Automations

An automation prints without anybody pressing a button: as soon as a file arrives in a folder, a program or a device sends data, a table gets new rows, an email comes in, or a time is reached. It is set up as a form in the browser under **Automations** and consists of five parts:

1. **Source** – where the data comes from.
2. **Data** – how it is structured. You show a sample, Setzerei suggests the structure and shows what it reads.
3. **Print** – which template, which printer, how many labels and which value goes where, with a preview of the finished label.
4. **Reply** – who is told about the result.
5. **Rules and account** – protection against printing twice, attempts, and the account the automation prints with.

There is no place for program code, neither scripts nor commands of the operating system. Values are combined with fields, texts, formulas and replacement tables.

**Contents:** [First automation](#first-automation) · [Before the first one](#before-the-first-one) · [Sources](#sources) · [Structure of the data](#structure-of-the-data) · [Printing](#printing) · [Replies](#replies) · [What happens to an input](#what-happens-to-an-input) · [Daily work](#daily-work) · [Security](#security) · [Limits](#limits) · [Speed](#speed) · [API](#api)

## First automation

A business system writes files like this one into a folder. Every line is to become labels:

```csv
Item;Description;Unit;Quantity
FM-10042;Ball bearing 12 mm;PC;2
FM-10110;Spacer brass;SET;1
```

1. **Settings → Automations: access** – an administrator enters the folder, for example `D:\exchange` or `\\server\exchange`.
2. **Automations → New automation → Tables from a folder.** Choose the folder and, if you like, a folder inside it.
3. Drop a file on the sample. Setzerei recognises the separator and the header row and shows the records.
4. Choose the template and the printer. For *Labels per record* choose the field `Quantity`. Fields of the label that have the same name as a column are filled by themselves; for the others choose the column.
5. **Trial first** starts the automation without printing: it reads real files and shows what would come out. *Print for real from now on* switches over.

Printed files are then in the folder `done`, faulty ones in `failed`, next to a text file with the reason.

## Before the first one

| What | Where | Why |
|---|---|---|
| Folders | Settings → Automations: access | Automations reach only these folders and what is below them. |
| Mail servers | Settings → Automations: access | Name and port of the servers whose mailboxes automations may read, for example `imap.example.com:993`. Without an entry no mailbox can be read. |
| Address and ports for devices | Settings → Automations: access | TCP inputs listen on `127.0.0.1`, ports 9200 to 9299, until an administrator sets another address. |
| Data connections | Data → Data connections | For databases. If the automation marks or changes rows, turn on *Automations may write here*, see [data-connections.md](data-connections.md#writing). |
| Targets for webhooks | Administration → Webhooks | Automations call only these. |
| An account | Users → API access | Recommended: an API access just for the automation, with the right to print only what it needs. |
| Default language, time zone | Settings | Error texts for other systems use the default language, schedules the time zone. |

Permissions: `automation.view` shows automations and runs, `automation.control` starts, stops and repeats, `automation.manage` changes the setup. The content of inputs and the printed values are visible only with `automation.manage` or `history.viewValues`.

## Sources

### Folder

A file counts as completely written when its size and time stay the same for the *settle time* (2 seconds) and no program has it open for writing. The files are taken oldest first or by name. A file that is still growing holds back the ones after it, so that the order stays right.

Setzerei moves a file it takes into the hidden folder `.setzerei` below the watched one, and from there to the folder for finished or failed files. Files whose names begin with a dot and links are ignored; folders inside the watched folder are not searched. Best practice for the writing program: write under another name such as `order.tmp` and rename to `order.csv` when finished.

A file that cannot be read or moved, for example because the server has no right to it, does not stop the others: it is skipped, the automation shows its name and the reason, and it is tried again with longer and longer pauses. If `done`, `failed` or `.setzerei` is a link that leads out of the entered folder, nothing is read or written through it and the automation reports a problem.

The server needs the right to read, write and delete in the folder. On a share this is the right of the account the server runs with; a Windows service that runs as *Network Service* reaches a share as the computer account.

### HTTP

Every automation has an address and a key of its own. The key opens this one input and nothing else.

```bash
curl -X POST "https://labels.example.com/api/v1/inputs/<id>" \
  -H "Authorization: Bearer sta_…" -H "Content-Type: application/json" \
  -d '{"order":"A-4711","items":[{"Item":"FM-10042","Description":"Ball bearing","Quantity":2}]}'
```

- The key may also stand in the header `X-Api-Key`. It never belongs in the address, because addresses end up in logs.
- Parameters of the address become fields: `…/inputs/<id>?Item=FM-1&Quantity=2`. `?fileName=order.csv` names the input in the list of runs.
- `Idempotency-Key: <your number>` identifies the request. A repeated request with the same key does not print again, even if the content differs, and a new key prints even if the content is the same.
- A new key can be created at any time. The old one is then invalid at once or, if you wish, only after some hours (30 days at most), so that there is time to enter the new one everywhere. The form shows when each of the two was last used.
- If the answer does not arrive, send the same request again: nothing is printed twice.

| Status | Meaning |
|---|---|
| 200 | Done. With the answer *after printing* everything is printed; with *immediately* the print jobs are accepted. A trial run also answers 200, with `"trial": true`. |
| 202 | Accepted, but not finished within the waiting time. Do not send it again as new. |
| 401 | The key or the address of the sender is wrong. |
| 409 | Stopped automation, locked account, cancelled, or unclear whether it was printed. |
| 413, 422 | The input is too large, or it cannot be printed; `error` says why. |
| 429, 503 | Too many wrong keys, or more than 10,000 inputs are waiting. Try again later. |

### TCP

For scales, scanners, machines and old programs that open a connection and send text. The automation gets a port of its own. A transmission ends when the connection closes, with an end mark such as `<CR><LF>` or `<ETX>`, after a fixed number of bytes, or after a pause. If a device sends several lines per label, the line end is not a suitable end mark; choose the pause or the real end mark of the device.

One sender may keep 30 connections open, one automation 50. When they are all in use, the one that has been quiet for longest makes room, as long as it has been quiet for 5 seconds and is not in the middle of a transmission. If there is none, the new connection is closed at once and the automation shows it. Devices that send only from time to time should therefore close the connection after sending or connect again when it is gone. A transmission that stops in the middle for a minute is an error and is not printed.

TCP has no key and no encryption. Limit the input with *Only from these networks* and use it only in your own network.

### Database

A table or view of a [data connection](data-connections.md). Three ways to recognise new rows:

| | How | Setzerei writes |
|---|---|---|
| **By a flag** (recommended) | Rows with the value for *to be printed* (or an empty field) are read. Afterwards the flag is set to *done* or *error*. | the flag |
| **By a rising number** | Everything above the highest number so far. Needs a numeric column that only grows. A row that is stored later with a smaller number is missed, for example if transactions overtake each other. | nothing |
| **Delete printed rows** | For pure transfer tables. Rows with errors stay and are not tried again. | deletes |

A flag column for an existing table, here for SQL Server:

```sql
ALTER TABLE dbo.ShippingLabels ADD Printed varchar(10) NULL;
GRANT SELECT, UPDATE (Printed) ON dbo.ShippingLabels TO labels;
```

The key column must identify every row. Setzerei checks this before it changes or deletes: if the value fits no row or several, nothing is changed, the row is not printed again, and the automation says why. Numbers, dates and times are compared exactly, not as they would look on a label. If a flag cannot be written after printing, Setzerei tries again and does not print the row a second time in the meantime.

### Schedule

At fixed times, on chosen days, or at equal intervals; with fixed values or with all rows of a table or view (20,000 at most). If the server was off, a missed time is skipped, or, with *Catch up on a missed time*, printed once. This also applies when the automation was stopped by hand.

### Mailbox

Attachments or the text of emails, by IMAP with user name and password. Only emails from the entered senders (addresses, or whole domains as `@example.com`) and, if wanted, with a certain subject are read; the others remain untouched. The server is chosen from those an administrator has entered. Sender addresses can be forged, so do not trigger anything sensitive this way. Several matching attachments of one email are separate inputs.

## Structure of the data

| Structure | Records and fields |
|---|---|
| Table with separators (CSV) | One record per line; names from the header row or entered. |
| Fixed width | One record per line; a field is a position and a length. Select a value in the sample and choose *Make a field*. |
| JSON, XML | *List that holds the records* names it, for example `order.items`. Fields inside it are called `order.items.sku`, fields around it, such as `order.number`, are available in every record. |
| Free text | The whole text, every line, or sections are a record. A field stands between two texts (`NET:` and `kg`), at a fixed position, or matches a regular expression. |
| Printer commands of another system | The label that an old program sends (ZPL, EPL, TSPL and others) is not printed but read: its texts and codes become the fields `F1`, `F2`, … in their order. So a new template replaces an old layout without a change to the old program. |
| Job files | Files that name template, printer and quantity themselves, in the formats that [Plakette](https://github.com/ict-baden/plakette) reads in its hotfolders. |
| Form data | `name=value&name=value` as from a web form. |

The character set is recognised (UTF-8, UTF-16, otherwise Windows-1252) or chosen under *More options*.

### Numbers

The number of labels, copies and conditions with *greater than* or *less than* need numbers. Texts on the label are never changed. Setzerei reads `12`, `12,00`, `12.5`, `1.234,5`, `1,234.5` and `1.000.000` by themselves. **A single separator with exactly three digits after it, such as `1.000` or `12,500`, can mean a thousand or one**: this is an error, and nothing is printed. If the data contain such numbers, choose under *More options → Numbers in the data* which sign separates the decimals. The setting then applies to every number in the input:

| Setting | `1.000` | `12,500` | `1.234,5` | `1,234.5` |
|---|---|---|---|---|
| Automatic | error | error | 1234.5 | 1234.5 |
| Comma for decimals | 1000 | 12.5 | 1234.5 | error |
| Point for decimals | 1 | 12500 | error | 1234.5 |

Real numbers in JSON (`"weight": 1.250`, without quotation marks) and in numeric columns of a database are never ambiguous; there the point always separates the decimals. Formulas read numbers by the rules of Plakette, in the notation of the default language.

### Fields of the server

Besides the fields of the input there are fields of the server:

| Field | Content |
|---|---|
| `$file`, `$sender`, `$subject` | File name, address or sender, subject |
| `$now`, `$date`, `$time` | Time of arrival, as `2026-12-23T08:15:00` or in the notation of the default language |
| `$record`, `$records` | Number of the record, number of all records |
| `$run`, `$automation` | Id of the run, name of the automation |
| `$template`, `$printer`, `$quantity`, `$copies`, `$jobName` | Only for job files: what the file names |
| `$result`, `$labels`, `$jobs`, `$error`, `$errorCode` | Only in replies |

## Printing

**One print** consists of a template, a printer, the number of labels and the values. Several prints with conditions choose between templates or printers, for example *Country is one of `CH; NO`* → customs label on *Shipping 2*, all others → standard label on *Shipping 1*. Normally the first matching print counts; *Carry out all matching prints* prints several labels per record. A record that matches no print is an error, unless you choose to skip such records.

**A value** comes from a field, is a text with fields such as `Order {order.number}` or a formula:

| Task | Formula |
|---|---|
| Quantity in boxes of 12 | `ROUNDUP([Quantity]/12; 0)` |
| Best before in six months | `TEXT(EDATE(TODAY(); 6); "dd.MM.yyyy")` |
| Express or standard | `IF([Weight] > 30; "freight"; "parcel")` |

The functions are the ones of Plakette. In addition, a value can be cleaned of control characters, looked up in a [replacement table](data-connections.md#replacements), written in capitals, shortened, and replaced by another text when it is empty. A replacement table is also the way to turn the printer names of a business system into those of Setzerei.

**Template or printer from the data:** instead of a fixed one choose a field. The account of the automation decides what it may use, so a file cannot name a template the account may not print.

**All or nothing:** before the first label, all records are checked. If one is wrong, nothing is printed, and the message names the record. If an administrator blocked a printer for automations, automations do not print on it.

## Replies

| Reply | Content |
|---|---|
| Direct answer (HTTP, TCP) | JSON, or a text of your own such as `OK {$labels}` |
| File | JSON or your own text, with a name such as `{$file}.result.json`, in an entered folder. It appears only when it is complete. |
| Database | Changes the row with a certain key or adds one, for example `Printed_at = {$now}` |
| Webhook | JSON to an entered target, signed as described in [api-history.md](api-history.md) |
| Entry in the history | Can trigger an alert |

Each can be limited to success or to errors. The JSON:

```json
{ "automation": { "id": "…", "name": "Warehouse" }, "run": "…", "number": 94, "state": "done", "trial": false, "input": "order_0714.csv",
  "records": 2, "skipped": 0, "labels": 3, "printed": 3, "receivedAt": "2026-12-23T08:15:00Z", "finishedAt": "2026-12-23T08:15:01Z",
  "jobs": [ { "id": "…", "template": "Article", "printer": "Line 3", "state": "printed", "labels": 3 } ],
  "error": null }
```

`state`: `queued`, `running`, `printing`, `done`, `empty` (nothing to print), `duplicate`, `failed`, `unclear`, `canceled`. For an error, `error` is `{ "code", "key", "args", "message", "fields" }`; `message` is a sentence in the default language of the server.

A reply that fails is tried again up to ten times. After a failure in between it can arrive twice, so recognise it by `run`.

## What happens to an input

- **One server at a time.** With several servers on one database, exactly one works on an automation. If it fails, another one takes over within about a minute. HTTP inputs are accepted by every server.
- **In order.** The inputs of one automation are processed one after the other, those of different automations side by side (four at a time per server, adjustable).
- **At most once.** An input is stored before anything else happens, and every print job has a fixed key. After a crash the work continues where it stopped, without printing twice.
- **The same input again** is not printed within 24 hours (adjustable, or switched off). It appears as *duplicate, skipped*. The same is: the same content and, with HTTP, the same parameters of the address; also the same file name, sender or subject if the automation uses `$file`, `$sender` or `$subject` for a value, the template, the printer, the quantity or a condition. An input of which nothing was printed, because it failed or its print jobs were cancelled in time, does not count, so a corrected or repeated file prints.
- **An input that takes the server down** twice while it is read or its print jobs are created is put aside as an error and not tried again by itself. Print jobs the queue had already accepted are printed and counted; the others fail visibly, and nothing is printed twice.
- **Repeated attempts** only happen while nothing has been printed yet, for example when a database cannot be reached. Once data has gone to the printer there is no automatic second attempt. If the connection breaks off in the middle, the run is *unclear*: look at the printer and decide.
- **If the source fails** (share gone, wrong password), the automation keeps trying with longer and longer pauses, shows the reason, and reports `trigger.stopped` and later `trigger.recovered` in the history, which can trigger an alert.
- **If the account is locked**, inputs wait until it is available again or another one is entered.

## Daily work

**Runs** show every input with its records, values, print jobs and errors. *Process again* prints an input once more with the present setup; if something was already printed, Setzerei asks first. *Use as sample in the setup* takes a failed input into the form, to see and correct the mapping with it.

**Draft and active setup:** changes are stored as a draft and only apply after *Activate*. Until then the automation works with the previous setup. *Versions* keeps every activated one; *Load into draft* brings an older one back.

**Stop** finishes what has already gone to the printer and leaves new inputs where they are: files stay in the folder, devices and programs get an error. After the start it goes on.

**Deleting** removes the setup, the runs and the key. Files that are still waiting are put back into the watched folder under their old names and are not printed. If that is not possible, for example because the share is gone, Setzerei says where they are and asks before it deletes. Inputs from other sources that are still waiting are dropped; the question names their number.

**Trial run** handles the source like the real operation: files are moved, flags are set. It prints nothing and sends no file, database, webhook or history replies.

**Restoring a backup** stops all automations and shows a notice, because inputs since the backup would otherwise be printed twice, and because a copy for tests must not take the data away from the real server. Check the sources, then start them.

## Security

- An automation has exactly the rights of its account. Only an account that you may use yourself, or one whose rights do not exceed yours, can be entered. If its rights are reduced, that applies immediately.
- Folders, mail servers, ports, data connections and webhook targets are entered by administrators. Whoever sets up automations can only choose from them.
- Keys of HTTP inputs are stored as a hash and shown once. Wrong ones are slowed down per address and appear in the audit log. Passwords of mailboxes are encrypted with the master key and never shown again; they are asked for again when the server or user name changes.
- Errors in lists, runs and the history show values from inputs only to those who may see values; others see `…` in their place. What another mail server answered stands only in the log of the server.
- Whoever can write into the folder, the table or the port can print. Protect them accordingly.
- XML is read without document types and external references and may be nested up to 65 elements deep, regular expressions and formulas have a time limit.

## Limits

100,000 records, 2,000 fields and 5 million values per input, 10 MB per input (adjustable), 5,000 print jobs per input, 50 prints per automation, 10,000 waiting inputs per automation. Runs are kept for 90 days, inputs and values for 14 days (**Settings → Automations: runs**).

## Speed

Measured with simulated printers on one computer with 24 logical processors, server, callers and database together, while other programs were running. One small label per input, eight automations, 32 callers, mean of two runs each in December 2026:

| | SQLite | PostgreSQL |
|---|---|---|
| HTTP inputs, printed per second | about 90 | about 290 |
| Time to the answer after printing, middle / 95 % | 340 / 510 ms | 95 / 180 ms |
| Files in one folder, one after the other | 58 per second | 79 per second |
| One file with 10,000 records on one printer | 7.3 s | 7.8 s |

Under this load SQLite is limited by its single writer. The time for a single input without other load, real printers, shares and slow networks were not measured. Records of one file that go to the same template and printer become one print job, which is by far the fastest way. To measure on your own hardware see [development.md](development.md#throughput).

## API

All with the rules of [api-foundation.md](api-foundation.md); the description of all fields is in the OpenAPI document of the server.

| | |
|---|---|
| `GET /automations`, `POST /automations` | List; create `{ "name", "description"?, "definition" }` |
| `GET`, `PATCH`, `DELETE /automations/{id}` | `problems` in the answer names what is still missing in the draft. `DELETE …?leaveFiles=true` deletes even if waiting files cannot be put back (`SET-6135`). |
| `POST /automations/{id}/activate` `{ "version", "trial"? }` | Draft becomes active and starts |
| `POST /automations/{id}/start` `{ "trial"? }`, `/stop`, `/acknowledge`, `/discard`, `/copy` | |
| `POST /automations/{id}/key` | New key for the HTTP input. The old one is invalid at once, or after `{ "graceHours": 24 }` hours (0 to 720). |
| `GET /automations/{id}/versions`, `POST …/versions/{number}/restore` | |
| `POST /automations/preview`, `/preview/label`, `/suggest`, `/test-source` | What the form uses |
| `GET /automation-runs`, `/{id}`, `/{id}/input` | Runs, one run, its input |
| `POST /automation-runs/{id}/repeat`, `/cancel` | |
| `POST /inputs/{id}` | HTTP input, with the key of the automation |

To take an automation to another server, read `definition` and send it with `POST /automations`; ids of data connections, templates, printers and the account have to be adjusted.
