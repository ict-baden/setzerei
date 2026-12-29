# Backup and restore

A backup consists of two parts: the **database** and the **master key** (file `schluessel` in the data folder, or `SETZEREI_MASTER_KEY`). Stored secrets, for example passwords of data connections, can only be read with the matching key. Whoever has both can read them, so keep the two in different places.

## SQLite

```bash
setzerei backup                                  # into the folder "backup" of the data folder
setzerei backup --output /mnt/backup/monday.zip
setzerei backup --include-key --output …         # with the master key; keep this file safe
```

The command works while the server runs. It takes a consistent copy, checks it and packs it together with a checksum. An existing file is never overwritten. If the server uses another data folder, add `--data <folder>`. Copying `setzerei.db` by hand while the server runs does not give a usable backup.

Before an update changes the structure of the database, the server makes a backup by itself (`vor-aktualisierung-….zip`) and keeps the last three.

### Every day

*Administration › Storage and backup* shows the backups on the server, makes one at once and leads to the schedule (*Settings › Backups*): every day at a chosen hour, keeping the last 14 or as many as you set. The first one is made a few minutes after switching it on. Only backups made by the schedule are removed; those made by hand and the database set aside while restoring stay until somebody deletes the file. If a backup fails, the page and a notice say so, and the server tries again. Permission: `operations.backup`.

These files lie on the same computer as the database. Copy the folder `backup` of the data folder to another one regularly, and the master key separately; the scheduled backups never contain it. They cannot be downloaded or deleted in the browser on purpose: a backup contains all data, and an account in the wrong hands should reach neither the copies nor the originals.

### Restore

1. Stop the server.
2. `setzerei restore monday.zip`
3. Start the server.

The command checks the file completely before it touches anything. The present database is kept in `backup` as `vor-wiederherstellung-….db`; if a step fails, it stays in use. At the next start the server cleans up what belonged to the old state: all sessions end, so everybody signs in again, and work that was in progress is stopped. If the backup contains the key, the key is restored too; otherwise a note says whether the present key fits. A backup of a newer version is refused: update Setzerei first.

**The old state comes back completely.** Users, roles, API keys and passwords that were removed or changed after the backup are valid again, and so are keys of [other servers](environments.md) and blocks of [computers](agent.md) as they were then. Go through them after every restore, and withdraw again what had been withdrawn. Accesses of programs and of devices on the network drive end with a restore; people create new ones.

**Counters go back to the state of the backup.** Every number printed after the backup would be given out a second time. This concerns shared counters and templates that remember their last number themselves. The server points out both after a restore and names the templates. Compare them with the last labels before you print again: set shared counters under *Data › Variables*; for a template, enter the first number when printing, or, if it does not ask for one, set a higher start value in Plakette and check the template in.

## PostgreSQL

Use the tools of PostgreSQL. `backup` and `restore` refuse to work here.

```bash
pg_dump --format=custom --file=setzerei.dump setzerei
```

To restore:

1. Stop all servers.
2. Load the file into an empty database: `pg_restore --dbname=setzerei setzerei.dump`
3. Make sure that the matching master key is in place.
4. **Do not leave this out:** run `setzerei restore --after-pg-restore` on one server, with the same settings (`--data`, `SETZEREI_…`) as usual.
5. Start the servers again.

Step 4 does what `restore` does with SQLite: it ends the sessions of the old state and stops work that was in progress when the dump was made. Without it, sessions that have been ended since then would be valid again, and print jobs that were already printed would run a second time. The command refuses to work while a server uses the database; after a dump that is only a few seconds old, wait a minute. The notes above about users, API keys and counters apply here as well.

The server does **not** back up PostgreSQL before an update. Run `pg_dump` first.

## Check a backup

Restore it from time to time into an empty folder and start it on another port:

```bash
setzerei restore monday.zip --data ./check
setzerei audit verify --data ./check
setzerei --data ./check --urls http://127.0.0.1:9399
```

This test server acts like the real one: it reaches the printers and runs the automations. Separate it from the network before you start it.
