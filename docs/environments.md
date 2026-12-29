# Environments, sync and import

How to run more than one server, bring approved labels from one to the other, and take over what already exists.

## Name the environment

*Administration › Settings › General* holds the name of the server and its environment: development, test, production or one of your own, with a colour. Everything except production shows a coloured strip above every page, a badge next to the name, the environment in the title of the browser tab and in the subject of its mails (`[Test] …`). Webhooks carry it as `environment`, `setzerei-agent connect` and `status` name it at the computer, and programs learn it when they connect. Nobody then prints the test label in production by mistake.

## Sync between two servers

The target fetches, the source only answers. A typical pair: labels are designed and approved on the test server, the production server fetches the approved versions.

**1. On the source** (test): *Administration › Sync › Create access*. Give the other server a name, choose the folders it may see and what else it may fetch. The key is shown once. It can only read, only approved versions, and can be replaced or revoked at any time. Limit it to the network address of the other server if that is fixed.

**2. On the target** (production): *Administration › Sync › Add source*. Enter the address and the key, choose folders and the target folder. The address has to start with `https`; plain `http` is accepted only for the same computer. If this computer does not trust the certificate of the source, its fingerprint is shown. Compare it with the one on the other server before you accept it; from then on only this certificate is accepted.

**3. Look at the preview, then apply it.** The list says for every file whether it is new, a new version, moved or retired. Nothing changes before you press *Apply*. When you do, the target asks the source again: a version whose approval was withdrawn in the meantime, or that was replaced by a newer one, is left out and named in the report. Only a source with a [schedule](#by-schedule) is applied without a preview.

### What is transferred

| | |
|---|---|
| Files | The approved version with its number, comment, author and approval, folders, notes, tags. Without a workflow on the source every version counts as approved. Drafts never leave the source. |
| Web apps | Published state, without members. They arrive as a draft; publish them at the target after a look at them. |
| Automations | Active state. They arrive as a draft and switched off, so that nothing prints twice. |
| Global variables | Rules and first value. Current values, such as counters, stay separate on each server. |
| Data connections | Without passwords; enter them at the target. |

Passwords and keys are never transferred. Printers are different on every server: under *Assignments* you choose which printer, group or connection stands for the one the source names. Printers at a [computer with an agent](agent.md) can be chosen like any other. What still lacks an assignment is left out and reported.

### Changes at the target

By default files that come from a source are protected at the target: they can be printed, but only changed at the source, in the browser as well as on the [network drive](network-drive.md). Somebody who had checked a file out before keeps the unfinished work; the sync leaves this file alone and names it until it is checked in or discarded. Without this protection, a file changed on both sides becomes a conflict. You then decide per file: take the version of the source (yours stays as an older version), keep yours, or add the other one under a new name.

- **Approval withdrawn at the source:** the target shows who withdrew it, when and why, and an event appears that can trigger an alert. The file can still be printed here until you decide: *Retire* it, or *Keep* it. If the source approves it again, a retired file is put back into use. This is never decided by a schedule.
- **An older version at the source**, for example after a restored backup: it is named as older and waits for your decision, also under a schedule and also if the source normally takes precedence.
- **Deleted at the source:** only reported. The file stays at the target until you delete it.
- **Retired at the source:** retired at the target as well, if you leave this switched on.
- **Workflow at the target:** a fetched version does not skip it. If the target folder has a workflow, the version starts there at the first step.

### By schedule

A source can be fetched at fixed times or in intervals. A scheduled run has no preview: it applies everything clear without asking, leaves conflicts, withdrawn approvals and older versions alone and shows them. An interrupted or failed run appears in the history and can trigger an alert.

### If something goes wrong

A run can be stopped at any time, also while it compares, and continued. After a failure of the network or a restart of the server, *Continue* takes up where it stopped. Every file is compared with its checksum before it is stored. A file that is larger than this server allows is named in the preview and not fetched. Runs are listed with everything they changed; the page of a file shows from which server each version came, and who approved it there.

A server that was set up from a copy or a backup of the other one has the same identity, and the two refuse to sync. *Sync › This server* gives the copy its own.

## Archives

*Export as archive* in the library writes a ZIP with files, notes, tags and, if you want, all versions and who approved them. Files lie in the ZIP under their normal names; the index and older versions are in the folder `.setzerei`. Another server reads it under *Import*, with empty folders and with the notes and tags of folders. Permission: `library.import`.

What an archive says about its origin (server, author, approval) is text in a file that anybody could have changed. Setzerei therefore shows it as “according to the archive, not verified” together with the person who imported it. Versions fetched by a sync come from the source itself and carry no such note.

An archive is not a [backup](backup.md): it contains no accounts, settings, printers or history.

## Import existing labels

*Labels › Import* takes over what lies on workstations or shares: labels of Plakette, images, fonts and data files.

- **Upload** files, a whole folder or a ZIP in the browser, or
- read a **folder on the server**. An administrator first enters it under *Settings › Import*; nothing outside is accessible. The account of the service needs read access.

An import belongs to the person who started it. Nobody else sees it, can change it or read its report.

Everything is checked before anything is imported:

- Every label is opened and tested like an upload, with the same limits.
- **Images and data that are missing** are listed with the number of labels that need them. Add them and check again.
- **Absolute paths** such as `C:\Labels\Images\logo.png` are changed to the place in the library if the file is part of the stock. If only the file name matches, the report asks you to have a look. If several files fit, the path stays as it is.
- **Files that do not belong to the stock**, such as hidden files, `Thumbs.db` or `__MACOSX`, are left out; the report counts and names them. In an archive written by Setzerei every file of its index counts, whatever its name is.
- **Files that already exist** are left alone, get a new version, or are added under another name, as you choose.
- **Library folders of Plakette** bring their older versions along.
- **Settings of Plakette:** if its settings file or the file of its global variables is in the folder, printers and variables are offered as well. Both are recognised by their content. Printers are created switched off unless you choose otherwise. A counter then counts on the server; do not go on counting at the old place.

Imported versions are drafts wherever a workflow applies. They have to be approved here, whatever their state was before.

The report stays available and can be saved as CSV or Excel file. An import can be stopped and continued. *Read and check again* reads a folder on the server from the beginning, with changed and new files.

## Storage

*Administration › Storage and backup* shows what needs how much space, how long things are kept, and tidies up old drafts. Approved versions, the latest version and everything that a job, a sync or an approval still needs always stay. The preview shows exactly what would go. The rule for every night is in the settings of the library.
