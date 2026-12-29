# Development

The rules of the project are in [`CLAUDE.md`](../CLAUDE.md), the design in [`ARCHITEKTUR.md`](../ARCHITEKTUR.md) (both German). This page explains how to build, test and extend the server.

## Build and run

```bash
git submodule update --init
dotnet build Setzerei.slnx -c Release
dotnet run --project src/Setzerei -- --demo
```

`external/plakette` always points to a release of [Plakette](https://github.com/ict-baden/plakette), at present 1.8.1. After changing it, run all tests: `PlaketteParityTests` prints the examples of this release once with Plakette and once through the server and expects the same bytes, also for counters over many jobs. `ClientCopyTests` compares `src/Setzerei.Client` with the copy in Plakette. Then update the version in `THIRD-PARTY-NOTICES.txt`.

The demo listens on `http://127.0.0.1:9320`, keeps its data in a folder of its own under the temp directory and deletes it at the end. It ignores `setzerei.json` and all `SETZEREI_…` variables, so it never touches a real installation. Accounts and password are printed on the console, and so is the badge of the operator for trying a station (`#/arbeitsplatz`).

To work on a normal server with a separate folder:

```bash
dotnet run --project src/Setzerei -- --data ./data
```

Debug builds read `src/Setzerei/wwwroot` directly from the source folder: reload the browser to see a change. Release builds carry the files inside the program.

A package for one platform (`win-x64`, `linux-x64`, `linux-arm64`), built on any system:

```bash
dotnet publish src/Setzerei -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/win-x64
packaging/smoke.sh publish/win-x64/setzerei.exe
```

The agent is built the same way. Under Windows it needs the Windows target, because the queues of the system come from the spooler:

```bash
dotnet publish src/Setzerei.Agent -c Release -f net10.0-windows10.0.19041.0 -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/agent-win-x64
dotnet publish src/Setzerei.Agent -c Release -f net10.0 -r linux-x64 --self-contained -p:PublishSingleFile=true -o publish/agent-linux-x64
SETZEREI_TEST_AGENT=publish/agent-win-x64/setzerei-agent.exe dotnet test tests/Setzerei.Tests -c Release --filter "FullyQualifiedName~AgentProgramTests"
```

The package leaves out libraries of Plakette the agent does not need (`Setzerei.Agent.csproj`). With `SETZEREI_TEST_AGENT` the tests run against the finished file, which shows whether anything is missing.

`smoke.sh` starts the program with a temporary data folder and checks that it becomes ready and delivers the interface in all languages. Debug symbols are inside the libraries, the licence texts next to the program.

## Tests

```bash
dotnet test Setzerei.slnx
node --test tests/ui/*.test.mjs
```

`[DbTheory]` tests run on SQLite. If `SETZEREI_TEST_POSTGRES` contains a connection string they run a second time on PostgreSQL; every fixture creates a schema of its own and drops it afterwards. Creating the tables takes a lock for the whole database; on a computer with many cores limit the parallel tests (`dotnet test … -- xUnit.MaxParallelThreads=6`), otherwise some fixtures time out while they wait. On Windows a throwaway instance can be started from the binaries ZIP (`-Binaries` or `SETZEREI_PG_BIN`):

```powershell
$env:SETZEREI_TEST_POSTGRES = tools/dev/postgres.ps1 start -Binaries C:\pgsql\bin
dotnet test Setzerei.slnx
tools/dev/postgres.ps1 stop -Binaries C:\pgsql\bin
```

It listens on `127.0.0.1` only and does not touch an installed PostgreSQL. The script needs PowerShell 7.

`UpgradeTests` start the server with a database of an earlier state (`tests/Setzerei.Tests/Data/stand-1.db.gz`, sample data with the password of the demo and a master key made up for the test) and check on both databases that nothing is lost. For PostgreSQL the test builds the old structure from the migrations of that state and copies the rows. Such a file must not contain names of real computers, paths or accounts.

### Browser tests

```bash
npm ci --prefix tests/e2e
cd tests/e2e && node --test "*.test.mjs"
```

They start the latest build from `src/Setzerei/bin` on a free port with a data folder of its own and use an installed Chrome, Edge or Chromium without a window. Nothing is downloaded except `playwright-core`. Without a browser or without `npm ci` they skip themselves.

| Variable | Effect |
|---|---|
| `SETZEREI_BROWSER` | path of the browser |
| `SETZEREI_DLL` | path of another `setzerei.dll` |
| `SETZEREI_E2E=required` | fail instead of skipping (used in CI) |
| `SETZEREI_E2E_PARALLEL=<n>` | test files that run at the same time; one per four processors by default, at least two |
| `SETZEREI_E2E_SHOTS=<folder>` | save a picture of every page object at the end |

One of the tests opens all pages in all languages and reports missing texts, horizontal overflow and script errors. A new page belongs in its list.

`chain.test.mjs` follows a label through a freshly set up server: upload, printer, printing, queue, history, reprint, report, print API, data connection, counters under load and a hard restart in the middle of a transfer. `chain-approval.test.mjs` does the same with approval: a second person approves, a web app and an automation print, history and reprint, and nothing leaves after the approval is withdrawn. `saving.test.mjs` types into the pages while the answer to saving is held back; a new page that stays open after saving belongs in its list. Helpers in `support.mjs`: `startServer()` with `restart()`, which ends the process without warning and starts it again on the same data and address, and `startPrinter()`, a simulated printer on `127.0.0.1`.

`node tools/screenshots/screenshots.mjs <folder>` takes pictures of the demo for the documentation and for a visual check, with `--languages`, `--schemes light,dark` and `--width`.

### Throughput

The test project is also a program that measures how many print jobs per second are accepted and sent, on simulated printers:

```bash
dotnet tests/Setzerei.Tests/bin/Release/net10.0/Setzerei.Tests.dll --measure --jobs 20000 --printers 20 --callers 32
```

`--automations 8` measures automations instead: HTTP inputs with both kinds of answers, many files in a folder and one large file. With `--postgres` it uses the database from `SETZEREI_TEST_POSTGRES`.

### Continuous integration

[`build.yml`](../.github/workflows/build.yml) runs two Linux jobs side by side for pushes to `main` and pull requests: interface tests and server tests on both databases in one, browser tests in the other. For tags `v*`, and when the workflow is started by hand, the tests on Windows, the packages and the container for amd64 and arm64 run at the same time.

For a release, move the entries in `CHANGELOG.md` to a section with the version, set the version in `Directory.Build.props`, and push a tag `v1.2.3`. If every job succeeds, the last one publishes the image under `1.2.3`, `1.2` and `latest`, and the release with the packages, `SHA256SUMS.txt`, a software bill of materials and build provenance. The text comes from the section in the changelog (`python3 .github/scripts/release-notes.py v1.2.3` shows it). A tag such as `v1.2.3-rc1` becomes a pre-release and does not move `latest`.

### What the test project offers

| Class | Purpose |
|---|---|
| `SetzereiFixture` | A complete server on a real database in a temp folder: `StartAsync(kind)` is set up already, `StartEmptyAsync` is not, `StartNodeAsync` adds a second node, `RestartAsync` restarts on the same data. `Time.Advance(…)` moves the clock. |
| `TestClient` | HTTP client with cookies. `SignInAsync`, `SignInWithAsync(permissions)`, `Anonymous(address)`; answers are checked with `.Ok()` and `.Fails(error)`. |
| `EventReader` | Reads the event stream: `NextAsync("jobs")`. |
| `PrinterSimulator` (in `Setzerei.Core.Demo`) | Printer on `127.0.0.1` that keeps the received data, answers `~HS` and `~HQES` and can refuse, hang or abort after n bytes. |
| `AutomationServer` | A server with all modules, a simulated printer, a template and an approved folder: `ActivateAsync(definition)`, `Drop(file)`, `SendAsync(…)`, `RunsAsync(id, count)`. |

`EndpointTests` walks over **all** registered endpoints and checks sign-in, permission, origin and the pending password change. A new endpoint is covered without a new line there; success and outdated version need tests of their own.

Never use real printers or other network devices, not even for a quick try.

## The user interface

Static ES modules without a build step. The building blocks and an example page are described in [`ui/KIT.md`](../src/Setzerei/wwwroot/ui/KIT.md) (German).

## A module

A module consists of a folder in `Setzerei.Core` and one in `Setzerei/Api`. Everything is found by reflection; no central list has to be edited.

| Piece | How |
|---|---|
| Pages | files in `wwwroot/ui/pages`, entered in `ui/pages.js` |
| Module | public class implementing `IModule`, name as in `ModuleCatalog.Order` |
| Endpoints | class implementing `IApiModule`. Every endpoint states its access: `.Require(Permissions.X)`, `.SignedIn()` or `.Anonymous()`. The server refuses to start otherwise. |
| Tables | classes implementing `IMigration`, numbered from 1 without gaps per module. Append only; never change a released one. |
| Error codes | `public static readonly ErrorCode` in a static class, plus a row in [error-codes.md](error-codes.md) |
| Settings | `services.AddSettings(new SettingsSection<T>("module.name", permission)…)`, read with `ISettings.GetAsync<T>()`. `Restrict(field, permission)` asks for a further permission to change a single field |
| Scheduled tasks | `services.AddScheduledTask<T>()`; runs on exactly one node at a time |
| Event topics | `services.AddEventTopic("name", permission)`, then `IEventHub.Publish`; inside a transaction `PublishAfter(tx, …)`, which waits for the commit |
| Notices | `services.AddNoticeSource<T>()` |
| Metrics | `services.AddMetricSource<T>()`, names start with `setzerei_` |
| References to stored content | `services.AddContentReference(table, column)`; otherwise the cleanup deletes the content |
| Encrypted columns | `services.AddSecretColumn(table, column)`, so that the server notices a wrong master key |
| Revisions in use | `services.AddSingleton<IRevisionUse, T>()`, if something of yours refers to a revision; otherwise the removal of old drafts takes it |
| Demo data | class implementing `IDemoSeeder`; printers only through `DemoContext.AddPrinter` |

### Database

The same SQL runs on SQLite and PostgreSQL. The conventions:

- ids are `TEXT` (`Ids.New()`), times `BIGINT` milliseconds, booleans `INTEGER` 0/1, enumerations text
- placeholders in statements: `{BLOB}` for the column type, `{IN parameter}` for lists (`JsonList.Of(…)`), `{FOLD expression}` for comparisons without case
- names that have to be unique get a `name_key` column filled with `NameKey.Of`, with a unique index
- `Db.WriteAsync` may run the function again after a conflict on PostgreSQL. It must not have side effects outside the database: no printing, sending, rendering or publishing.
- lists go through `ListDefinition`, which holds the allowed filter and sort fields and pages by key

SQLite sorts names by code point, PostgreSQL by the collation of the database. Paging is stable on both; do not rely on a particular order of names in code.

### Rights

Services in `Setzerei.Core` check rights through `IAccess`; the declaration at the endpoint is only the first gate. What somebody must not see is reported as `common.notFound`. For lists use `access.Folders(right)` or `access.PrinterGroups(right)`, which describe the visible part for a query.

A new permission goes into `Permissions`. The administrator role gets it automatically. **Other built-in roles do not get it in existing installations**, because an update must not extend rights silently; mention it in the changelog.

After moving folders or printer groups, bump the matching stamp (`HierarchyStamps`) in the same transaction, so that cached rights are rebuilt on all nodes. After deleting them, call `IRightsMaintenance.TargetsDeletedAsync`.

### Audit log

Every change calls `IAuditLog.AppendAsync(tx, actor, entry)` in its own transaction. The entries form a chain, so writers wait for each other at this point: append as late as possible. Passwords and keys are recorded with `AuditChanges.Secret`, never with values.

### Texts

Texts are only in `src/Setzerei/wwwroot/i18n/<module>.<language>.json`, for the browser and the server alike (`ITexts`). Texts for the console and the log are German and stay in the code.
