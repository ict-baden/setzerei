# Print API

This page is for programs that print labels: an ERP system, a warehouse system, a machine or a script. There are two forms of the API. Both print through the same queues, with the same permissions and the same records.

| Form | Use it if |
|---|---|
| [Setzerei](#print), under `/api/v1/print` | you write something new. It gives access to jobs, queues and reprints. |
| [Plakette](#the-form-of-plakette), under `/api/v1/print`, `/zpl`, `/templates`, `/status` | you already print with the API or the command files of Plakette. Bodies in JSON, CSV or XML work unchanged. |

General rules such as the form of errors, lists and versions are in [api-foundation.md](api-foundation.md), all codes in [error-codes.md](error-codes.md). The machine-readable description is at `/api/v1/openapi.json`.

## Access

Create an API client under *Users → API access* and give it a role. The key appears once and is sent with every request:

```
Authorization: Bearer stz_…
```

| Permission | Allows |
|---|---|
| `print.submit` | print templates, check values, fetch printer data |
| `print.raw` | send finished printer data, and store templates that contain their own printer commands. This bypasses templates and their approval, so give it only to programs that need it. |
| `print.priority` | priorities above 0 |
| `history.reprint` | print jobs again |

The role also decides on which printers and from which folders the program may print. What it may not see is reported as not found.

A new API client may send 600 requests per minute; more are answered with 429 (SET-1008) and `Retry-After`. Change the limit at the API client, 0 means none. For large amounts it is better to send [several records](#several-records) in one job.

Use HTTPS as soon as the request leaves the computer. The key is readable otherwise.

## Print

`POST /api/v1/print/jobs`

```json
{
  "template": "Versand/Paketaufkleber",
  "printer": "Versand 1",
  "quantity": 2,
  "values": { "Empfaenger": "Gartenhof Sommer GmbH", "Sendung": "340012345678" }
}
```

| Field | Meaning |
|---|---|
| `template` | path in the library, with or without `.plakette`, or the id. Required. |
| `revision` | a certain revision; otherwise the published one |
| `expectedRevisionId` | id of the revision your program has shown or checked. If another one would be printed, nothing is accepted: 409 (SET-3518). Without it nothing is compared. Servers that know the field list `expectedRevision` in `features` of `GET /client/compatibility`; older ones refuse it as unknown. |
| `printer` | name or id of a printer or a printer pool. Without it, the printer stored in the template is used. |
| `quantity` | number of different labels (counters move on), 1 if missing |
| `copies` | copies of each label, 1 if missing |
| `values` | values by the name of the variable. Unknown names are an error, so that a typing mistake is noticed. |
| `counterStarts` | start values of counters that ask for one: `{ "Platz": 17 }`. With an API key, a counter that remembers its last value begins a new series there, even with an earlier number; without a value it gives the next one. When a person prints, an earlier number counts as a reprint, and the counter returns to the next unused one. |
| `records` | [several records](#several-records) |
| `jobName` | name shown in the queue |
| `priority` | 0 to 9, higher ones are printed first |
| `holdUntil` | do not print before this time (ISO 8601 with offset) |
| `metadata` | up to 50 entries of your own, for example `{ "Delivery": "80012" }`. They appear in the history and can be searched there, but not on the label. |
| `onBehalfOf`, `computer` | person and workplace, for the label and the records. Permissions always come from the API client. |

Everything that can fail is checked before the job is accepted: permissions, approval, values, size, printer. Afterwards the answer is `201` with the job:

```json
{
  "id": "01a2a1b267cc7e009f055be395a1a6c3",
  "state": "queued",
  "name": "Paketaufkleber",
  "printer": { "id": "01a2…", "name": "Versand 1" },
  "template": { "id": "01a2…", "name": "Paketaufkleber.plakette" },
  "revision": "1.0",
  "labels": 2,
  "copies": 1,
  "createdBy": { "kind": "apiClient", "id": "01a2…", "name": "ERP" },
  "createdAt": "2026-03-02T08:15:04.112Z",
  "changedAt": "2026-03-02T08:15:04.112Z",
  "source": "api",
  "error": null,
  "repeated": false
}
```

`POST /print/check` takes the same body, uses no numbers and creates no job. Its answer also says whether the label fits the media entered at the printer: `fits` is `true`, `false` or `null` if nothing is known, `loadedMedia` describes them. Media that do not fit are a hint, not an error. `GET /print/form?template=…` lists the fields of a template with their rules. `nextNumber: true` marks a counter whose `default` is the next free number: do not send it back unchanged, otherwise two people get the same number.

`createdBy` has no `id` and an empty `name`, and `personHidden` is `true`, if the settings hide who printed. The same setting as in the history applies (*History: recording and persons*), with one exception: whoever looks after the queue (right *Manage jobs* on the printer) sees names on jobs that are open or unclear. Filter and search do not reveal hidden names either.

### Retry without printing twice

If the connection breaks, a program does not know whether the job was accepted. Send a key of your own with every job, for example the number of the document:

```
Idempotency-Key: delivery-4711-1
```

The same key with the same content returns the existing job within 24 hours, with status `200` and `"repeated": true`. The same key with other content is an error (409, SET-3503).

An answer 502, 503 or 504 from a proxy in front of the server says just as little: the job may have been accepted. Repeat it with the same key, never with a new one. If programs use `wait`, let the proxy wait longer than 60 seconds (nginx: `proxy_read_timeout 120s;`).

### Wait for the result

With `?wait=20` the answer comes when the job is sent or has failed, at the latest after 20 seconds (at most 60). The answer is `201` in every case; look at `state`. `GET /print/jobs/{id}?wait=20` does the same later.

| `state` | Meaning | What to do |
|---|---|---|
| `queued`, `sending` | on its way | wait |
| `waiting` | The printer cannot be reached or reports an error, `error` says why. Setzerei keeps trying. | nothing, or `retry`, or move the job |
| `held` | held by a person, by `holdUntil`, or because an approval was withdrawn (`error`) | `release` |
| `sent` | The printer took all data. That does not prove that the labels are printed; many printers do not report more. | – |
| `printed` | The printer reported afterwards that it has nothing left to print and was reachable the whole time, or a person confirmed it. | – |
| `unclear` | The transfer broke after it had begun, or the memory of the printer had to be cleared because of another broken transfer (`error` SET-3569). Labels may have been printed. **Setzerei does not send it again.** | look at the printer, then `confirmPrinted` or `confirmNotPrinted` |
| `failed` | finally failed | correct the cause and print again |
| `canceled` | canceled | – |

A job can go from `sent` to `unclear`, but only while the printer is still being asked for a confirmation. A program that has to be sure waits for `printed`, or asks a person if the printer cannot confirm.

A program must not repeat `unclear` jobs by itself either. That is exactly how labels are printed twice.

A job that is `queued` or `waiting` says in `item.wait` of `GET /print/jobs/{id}` what holds it up although nothing is wrong with the job itself: `reason` is `disabled` (printer out of service), `held` (queue on hold, with `comment`, `by` and `at`), `blocked` (an earlier job does not get through, with its `error`) or `queue` (its turn has not come, `before` counts the jobs ahead). Lists name only `disabled` and `held`.

### Several records

```json
{
  "template": "Versand/Paketaufkleber",
  "printer": "Versand 1",
  "records": [
    { "Empfaenger": "Gartenhof Sommer GmbH", "Sendung": "340012345678" },
    { "Empfaenger": "Blumen Nordlicht", "Sendung": "340012345679" }
  ]
}
```

All records become one job, and nothing is printed if one of them is wrong; the field is named like `records[1].Sendung`. `values` apply to all records, `quantity` and `copies` to each one.

## Jobs and queues

| Request | Effect |
|---|---|
| `GET /print/jobs` | list, newest first. `filter.state`, `filter.printerId`, `filter.open=true`, `q`, `limit`, `cursor` |
| `GET /print/jobs/{id}` | job with values, history and possible actions |
| `GET /print/jobs/{id}/preview?index=0` | picture (PNG) of a label |
| `POST /print/jobs/{id}/control` | `{ "action": "hold"\|"release"\|"retry"\|"cancel"\|"confirmPrinted"\|"confirmNotPrinted", "comment": "…" }` |
| `POST /print/jobs/{id}/move` | `{ "printer": "Versand 2" }`; the printer needs the same language and resolution |
| `POST /print/jobs/{id}/order` | `{ "move": "first"\|"up"\|"down"\|"last" }` |
| `POST /print/jobs/{id}/reprint` | print again, see below |
| `POST /print/jobs/bulk` | `{ "action": "hold"\|"release"\|"retry"\|"cancel", "ids": ["…"] }` |
| `GET /print/templates`, `GET /print/printers` | what the caller may print, and where. Templates: `q`, `sort` with `name`, `path` or `-` in front. Printers: with `width` and `height` in mm each one says in `fits` whether a label of this size suits its loaded media; leave out `height` for a variable length. |
| `GET /print/templates/recent` | up to six templates the caller printed last, within 90 days, with `printedAt` |
| `GET /print/queues` | queues of all visible printers |
| `POST /print/queues/{printerId}/hold`, `…/continue`, `…/clear` | hold a queue, optionally with `{ "reason": "…" }` that everybody sees, continue it, cancel its jobs |

What the state of a job does not allow is 409 (SET-3504). Changes are reported live as topic `jobs` of the [event stream](api-foundation.md#13-events-server-sent-events).

### Reprint

```json
{ "reason": "label damaged", "labels": [2, 3], "printer": "Versand 2" }
```

A reprint sends the stored printer data, byte for byte: same numbers, same date. With `"regenerate": true` the label is made anew from the same revision and values; counters that remember their last value move on, even if the job had a start value for them. `labels` counts the different labels from 1, `copies` changes the copies. If the approval of the template was withdrawn, neither way prints. The key against double printing applies here too.

Printer data and values are kept for a limited time (*Administration → Settings → Retention for reprints*). After that a reprint is refused with SET-3506 or SET-3507.

## Labels as a PDF or an image

Both requests take the same body as `/print/jobs` and answer with a file instead of printing. A printer is not needed. Permissions, approval and values are checked as for printing.

| Request | Answer |
|---|---|
| `POST /api/v1/print/pdf` | one PDF, one page per label in the size of the label, at most 1000 labels |
| `POST /api/v1/print/png` | one label: `image/png`. Several labels: `application/zip` with one image each, named `Paketaufkleber-0001.png`, `-0002.png` and so on; copies count as labels of their own. At most 500 labels. |

The image is what the printer would print, in black and white, one pixel per dot. `dpi` in the body of `/print/png` chooses 203, 300 or 600; without it the resolution of the template counts. One image may have at most 60 million pixels, all images of a request together 1500 million pixels and 64 MB; larger requests are refused with 422, or with SET-3513 if only the finished file turns out too large.

The numbers of counters are the current ones, but a file does not use them up and does not count as printed. Print the labels with `/print/jobs` if the numbers have to be unique. The audit log notes who fetched which template and how many labels.

```bash
curl --fail-with-body "https://labels.example.com/api/v1/print/pdf" -o labels.pdf \
  -H "Authorization: Bearer $SETZEREI_KEY" -H "Content-Type: application/json" \
  -d '{ "template": "Versand/Paketaufkleber", "quantity": 2, "values": { "Sendung": "340012345678" } }'

curl --fail-with-body "https://labels.example.com/api/v1/print/png" -o label.png \
  -H "Authorization: Bearer $SETZEREI_KEY" -H "Content-Type: application/json" \
  -d '{ "template": "Versand/Paketaufkleber", "dpi": 300, "values": { "Sendung": "340012345678" } }'
```

### Preview

`POST /api/v1/print/preview` draws one label for the screen, as PNG with grey levels, while somebody is still typing. Missing or wrong values are not an error here.

| Field | Meaning |
|---|---|
| `template`, `revision` | as for printing |
| `printerId` | id of a printer whose language and resolution count |
| `values` | values by the name of the variable |
| `index`, `quantity` | which label of how many, counted from 0 |
| `maxSize` | longest side in pixels, 64 to 4000, 1200 if missing |

## Test label

`POST /api/v1/print/test` with `{ "printer": "Versand 1" }` prints one label that needs no template: a frame, the name of the printer, its language, resolution, the size and the time. It goes through the normal queue and appears in the history with `source` `test`. `widthMm` and `heightMm` (10 to 300) default to the media entered at the printer, otherwise to 50 × 25 mm. It needs the right to print on the printer, and `print.submit` or `printers.manage`. `wait` and `Idempotency-Key` work as above.

## Finished printer data

`POST /api/v1/print/raw`, with `print.raw`:

- as body with `Content-Type: application/octet-stream`, the details in the address: `?printer=Versand%201&labels=1&jobName=…`
- or as JSON: `{ "printer": "Versand 1", "data": "<Base64>", "labels": 1 }`

The data goes to the printer unchanged. Setzerei does not check it.

## The form of Plakette

| Request | Effect |
|---|---|
| `GET /api/v1/status` | version and printers |
| `GET /api/v1/templates` | templates |
| `GET /api/v1/templates/{name}` | variables of a template |
| `POST /api/v1/print` | print one or several jobs |
| `POST /api/v1/zpl` | printer data of one job as text, nothing is printed |

```json
{ "label": "Versand/Paketaufkleber", "printer": "Versand 1", "quantity": 2, "variables": { "Sendung": "340012345678" } }
```

- Bodies: JSON (one job or a list), CSV (`text/csv`, first line with the names of the variables) and XML (`application/xml`). `label`, `printer`, `user`, `computer` may also stand in the address, which CSV needs.
- Texts may be in UTF-8, UTF-16 or the Western Windows character set (1252); the encoding is recognised.
- Of a template file with several labels, the first one is printed.
- Further columns of a CSV file are ignored. The other forms report unknown names.
- At most 1000 jobs per request, larger tables with `combine=1` as one job.
- `wait` works as above. Without it the answer comes as soon as the jobs are accepted.
- `Idempotency-Key` applies to the whole request.
- Printing into a file (`printToFile`) is refused (SET-3512), because the file would be written on the server.

The answer has one result per job:

```json
{ "ok": true, "results": [ { "ok": true, "message": "2 labels sent to Versand 1.", "labels": 2, "jobId": "01a2…", "state": "sent" } ] }
```

Several jobs are independent of each other: if one is refused, the others print anyway, `ok` is `false` and the status is 422. Errors have the form `{ "ok": false, "error": "sentence", "code": "SET-…", "requestId": "…" }`. The language of the sentences follows `Accept-Language`.

## Examples

All examples print two labels, wait up to 20 seconds and can be repeated safely.

### curl

```bash
curl --fail-with-body "https://labels.example.com/api/v1/print/jobs?wait=20" \
  -H "Authorization: Bearer $SETZEREI_KEY" \
  -H "Idempotency-Key: delivery-4711-1" \
  -H "Content-Type: application/json" \
  -d '{
        "template": "Versand/Paketaufkleber",
        "printer": "Versand 1",
        "quantity": 2,
        "values": { "Empfaenger": "Gartenhof Sommer GmbH", "Sendung": "340012345678" }
      }'
```

A CSV file, every line one label, all in one job:

```bash
curl --fail-with-body "https://labels.example.com/api/v1/print?label=Versand/Paketaufkleber&printer=Versand%201&combine=1&wait=20" \
  -H "Authorization: Bearer $SETZEREI_KEY" \
  -H "Idempotency-Key: tour-2026-03-02" \
  -H "Content-Type: text/csv" \
  --data-binary @tour.csv
```

### PowerShell

```powershell
$body = @{
    template = 'Versand/Paketaufkleber'
    printer  = 'Versand 1'
    quantity = 2
    values   = @{ Empfaenger = 'Gartenhof Sommer GmbH'; Sendung = '340012345678' }
} | ConvertTo-Json

$request = @{
    Method      = 'Post'
    Uri         = 'https://labels.example.com/api/v1/print/jobs?wait=20'
    Headers     = @{ Authorization = "Bearer $env:SETZEREI_KEY"; 'Idempotency-Key' = 'delivery-4711-1' }
    ContentType = 'application/json; charset=utf-8'
    Body        = [Text.Encoding]::UTF8.GetBytes($body)
}
$job = Invoke-RestMethod @request

switch ($job.state) {
    { $_ -in 'sent', 'printed' } { "Printed on $($job.printer.name)" }
    'unclear' { Write-Warning "Please check at $($job.printer.name) whether job $($job.id) was printed" }
    default   { Write-Warning "Job $($job.id): $($job.state) $($job.error.code)" }
}
```

It works in Windows PowerShell 5.1 and in PowerShell 7. Sending the body as bytes keeps umlauts intact in both.

### C#

```csharp
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using var http = new HttpClient { BaseAddress = new Uri("https://labels.example.com/api/v1/"), Timeout = TimeSpan.FromSeconds(90) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Environment.GetEnvironmentVariable("SETZEREI_KEY"));

var label = new
{
    template = "Versand/Paketaufkleber",
    printer = "Versand 1",
    quantity = 2,
    values = new Dictionary<string, string> { ["Empfaenger"] = "Gartenhof Sommer GmbH", ["Sendung"] = "340012345678" },
};

for (var attempt = 1; ; attempt++)
{
    try
    {
        // The same key for every attempt: the server prints once, no matter how often it is asked.
        using var request = new HttpRequestMessage(HttpMethod.Post, "print/jobs?wait=20") { Content = JsonContent.Create(label) };
        request.Headers.Add("Idempotency-Key", "delivery-4711-1");
        using var response = await http.SendAsync(request);
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (response.IsSuccessStatusCode)
        {
            Console.WriteLine($"Job {answer.GetProperty("id")}: {answer.GetProperty("state")}");
            break;
        }
        if ((int)response.StatusCode < 500) throw new InvalidOperationException(answer.GetProperty("error").ToString());
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && attempt < 5)
    {
        Console.Error.WriteLine($"Attempt {attempt}: {e.Message}");
    }
    if (attempt == 5) throw new InvalidOperationException("The label server does not answer.");
    await Task.Delay(TimeSpan.FromSeconds(attempt * 2));
}
```

## Throughput

Measured with `--measure` of the test server (see [development.md](development.md#throughput)) on a desktop computer with 24 logical processors: 20 simulated printers, 32 callers, one job per request, each made from a template with a barcode, stored and transferred completely.

| Database | Accepted | Sent |
|---|---|---|
| SQLite, 20,000 jobs | 640 per second | 430 per second |
| PostgreSQL on the same computer, 3,000 jobs | 500 per second | 480 per second |

The callers ran in the same process, so the network between caller and server is not included. Real printers are the limit much earlier.
