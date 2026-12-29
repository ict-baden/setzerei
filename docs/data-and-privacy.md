# Data and privacy

What a Setzerei server stores, where it connects, and how to delete it. In short: everything stays on your server. There is no telemetry, no update check and no account with us; ICT Baden receives no data. Whoever runs the server is responsible for the personal data in it.

## What is stored

Everything is in the database and in the [data folder](installation.md#data-folder) of the server.

| Data | Where to see and limit it |
|---|---|
| **Accounts:** name, user name, email address, language, groups, roles; passwords only as a hash | *Users* |
| **Sessions and accesses:** time, address, kind of browser or computer | *Users*, own account |
| **Print jobs and history:** who printed what, when, on which printer, with which values | *Administration → Settings*. By default the history is kept for 730 days, jobs for 365, printed values for 90 and printer data for 30. Recording of persons and of values can be limited or switched off. |
| **Audit log:** who changed what | *Audit log*. It cannot be changed, only exported. |
| **Library:** files with all revisions, their authors and comments, decisions and signatures of approvals | *Templates* |
| **Mails and webhooks** that wait or were sent | *Administration* |
| **Log files** of the server | data folder, 30 days by default |

Passwords and keys for other systems are encrypted with the master key of the server (file `schluessel`). [Backups](backup.md) and archive files contain the same data and have to be protected in the same way.

## Connections

The server connects only to systems somebody has set up on it: printers and agents, databases, mail server and mailboxes, sign-in services, webhooks and other Setzerei servers. The browser loads everything from the server itself, no fonts or scripts from elsewhere. Links to the documentation and to ict-baden.de open only when somebody clicks them.

The demo (`--demo`) uses made-up data in a temporary folder and deletes it at the end.

## Deleting

- **A person:** delete the account. How long the name stays in the history follows the settings for the history.
- **Printed values and jobs:** shorten the periods in the settings, or wait for them.
- **Everything:** stop the server, `setzerei service uninstall`, then delete the data folder, the PostgreSQL database if you use one, archive files and backups.

If you ask for help, please do not send databases, keys or labels with confidential contents; see [SUPPORT.md](../SUPPORT.md).
