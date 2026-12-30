# Limitations

This list names what is missing or behaves differently than you might expect.

## Not available yet

| Area | State |
|---|---|
| Opening templates in Plakette | *Open in Plakette* starts the program directly and needs Plakette 1.8.0 or later on the computer, [connected to this server](https://github.com/ict-baden/plakette/blob/main/docs/server.md). A browser does not say whether a program accepts the link; if nothing comes to the front within two seconds, the page explains what may be missing. The [network drive](network-drive.md) works with every version. |
| Printing without a connection | The server says which approved templates a workstation may keep and for how long ([API](api-approval.md#6-printing-without-a-connection)). Plakette does not keep or use them yet. |
| Automation | Serial ports, print jobs sent to a TCP server by the automation itself, SOAP and starting programs or scripts are not available. |
| Email | Sign-in to the mail server works with user name and password only. OAuth 2.0, which some hosted mail services require, is not available. There is no password reset by mail: an administrator sets a new password, or the command `admin reset-password` does. |
| Reports | Reports are not sent by mail on a schedule. |
| Second factor | Not available for own accounts. A sign-in service with OpenID Connect can ask for one. |
| Scheduled backups | For SQLite only, into the data folder of the server. PostgreSQL is backed up with its own tools, see [backup.md](backup.md). |

The server passes the permissions `client.…` on to Plakette, which decides what it does with them.

## Operation

- **SQLite is for one server.** A second server on the same data folder refuses to start. Several servers need PostgreSQL and the same master key.
- **PostgreSQL** is tested with version 18.
- **Linux** needs glibc 2.38 or newer (Ubuntu 24.04, Debian 13). Alpine Linux (musl) does not work.
- **Order of names:** SQLite sorts names by code point, so “Ä” comes after “Z”. PostgreSQL uses the collation of the database.
- **The service** of server and agent is set up and started for every release on Windows Server, Debian 13, Ubuntu 24.04 and Fedora 45, and was tried on Windows 11. Other systems have not been tried.
- **Packages** for Windows are not code-signed, so Windows may ask before the first start. There is no MSI and no .deb package.
- **Windows printer drivers** are not used for drawing. Queues of Windows, at a computer with the [agent](agent.md), get finished printer data. A server on Windows does not offer its own queues; set up the agent on the same machine for them.
- **Updates:** permissions that are new in a version are given automatically to the administrator role only. Other roles, including the built-in ones, have to be extended by hand.
- **Audit log:** the chain shows changed, missing and removed entries, and its end is sealed with the master key. Somebody who can only write to the database cannot shorten or recalculate it unnoticed. Somebody who has the database *and* the master key can. If that matters, note the last number and its check value outside the server (they appear when the log is verified and in the server log at every start) or export the log regularly.
- **Wrong passwords** make the address wait, not the account. An attacker with many addresses gets the configured number of attempts from each of them; choose the password rules accordingly.
- **Unencrypted access** from other computers is possible if you configure it. The interface then shows a permanent warning.

## Network drive

- **Tested with requests only.** The automatic tests send what the Windows WebClient, the Finder and common Linux programs send according to public documentation. No real client has been connected yet.
- **Windows** signs in only over HTTPS and opens files up to 50 MB, unless an administrator raises the limit on the computer.
- **Comments:** programs cannot ask for one. Where comments are required, a saved file waits for checking in under *Connect programs*.
- **Approval** with its signatures works in the browser and through the API, not on the drive.
- **Emptying a file** by saving it with 0 bytes is ignored for existing files, because several programs do this in the middle of saving.
- **File attributes of Windows** (creation time, read-only, hidden) are accepted and not kept.
- **Locks** apply to single files, not to folders.
- **Combining saves:** two saves within the time from the settings become one revision, even if they were meant as two. Check the file out and in, or set the time to 0, if every state matters.

## Library

- **Fonts of the library** are used where a template names a font of the printer, and through the list of replacements. A template that names a font family by its name needs that family installed on the server; otherwise the replacement or a similar font is used, and the template shows a warning.
- **A preview that takes too long** is given up after 30 seconds, but the drawing itself cannot be interrupted. It keeps its place until it is finished, so a few very heavy templates can slow down the previews of others. Printing is not affected.
- **The check of a template** when it is saved, imported or synced is given up after 60 seconds in the same way. Only a few checks run at the same time; others wait.
- **Content that took the server down twice** is refused until another version of the server runs, see [installation.md](installation.md#if-the-server-breaks-down). With several servers, each computer counts for itself for checks and previews.
- **Queries in SQLite files** of the library stop after the time limit of the connection, 30 seconds without one. A single text or value in such a file may have at most 1 MB.
- **References are not followed when moving:** a template that uses `../Images/Logo.png` shows the image as missing after it was moved to a folder where this path leads nowhere.
- **“Used in”** names web apps, stations, automations, data connections and syncs, and templates for variables and data connections. It does not name templates that show an image or a CSV file by its path, nor names an automation takes from its data.
- **Search in the content** covers texts, barcodes, variables and names of objects of the latest revision, not the content of tables or attachments.
- **Comparison as an image** exists for templates and images, the list of changes for templates only. Pictures with more than 30 million dots (about 680 × 680 mm at 203 dpi) are not compared as an image; that includes two labels whose common area is that large.

## Approval

- **Signature with OpenID Connect:** the provider is asked to sign the person in again. The server checks the time the provider reports; a provider that reports none is trusted to have asked. The signature is an electronic record with name, time, meaning and check value of the content, not a qualified electronic signature with a certificate.
- **Four-eyes rule** compares accounts. Somebody with two accounts, or with the password of somebody else, is not recognised.
- **Images and data:** an approval records the files with a fixed path. It does not cover paths that contain values (`../Images/{Country}.png`) and the content of data connections; the dialog names them before the decision. Give folders with such images a workflow of their own.
- **CSV files** with a fixed path are recorded too, so new rows are printed only after the next approval. Use a data connection for data that changes.
- **Files taken over** by a new workflow, or approved before images and data were recorded, get theirs recorded within a minute, as they are then.
- **Printing without a connection** checks only the template; the workstation is responsible for the images it has kept.
- **After a restore** of a backup, planned approvals that fell due in the meantime are not carried out by themselves; planned withdrawals are.
- **Mails** go to at most 200 people with the right role.
- **Finished printer data** (permission “Send printer commands”, `print.raw`) and labels from other programs do not come from a template, so no approval applies to them.

## Sync and import

- **One direction per source.** Two servers can fetch from each other, but a file has one origin; a version that comes back to a server it has passed is recognised and not fetched again, over any number of servers up to 64. An archive carried by hand interrupts this chain, and so does a new identity (*Sync › This server*): what it fetched before then counts as coming from elsewhere.
- **A source with an older version of Setzerei** does not say which approvals were withdrawn; its files are then reported as deleted there.
- **Keys for some folders only:** paths outside these folders are shortened to the name. Not shortened are paths that an automation puts together from values (`{Article}` in the path), because the text is a rule and not a place.
- **Chosen folders** come with all their subfolders; single subfolders cannot be excluded. If a chosen folder no longer exists at the source, its files are reported as deleted there, without a warning of its own.
- **Only the approved version** of a file is transferred, not the versions between two runs.
- **Members of web apps**, the values and printers entered for them, accounts, roles, workflows and settings are not part of a sync.
- **Replacement tables and webhooks** are assigned, not transferred: create them at the target first.
- **Files deleted at the target** are not fetched again unless you decide so in the preview.
- **Import** reads the formats Plakette reads itself. Labels of other programs have to be converted in Plakette first.
- **Settings of Plakette:** printers at a serial port cannot be used from a server. Printers of the operating system are taken over by name and work only if the server has a queue with this name. Passwords are never read.
- **Tested** with two servers on one computer. Links with much delay or proxies that change the content have not been tried.

## Printers

- **State:** devices that emulate the language of another manufacturer, the raster languages, LPR and queues of the operating system only show whether they can be reached, not whether labels or ribbon are missing.
- **Search** covers IPv4 networks an administrator has entered, with at most 4096 addresses each. Printers in other networks have to be entered by hand or imported.
- **Pools** are not part of the CSV export and import, because their members do not fit into a table.
- **Moving a printer to another address** keeps its history. The state starts again as unknown.

## Computers with an agent

- **Windows queues** are tested with a replacement for the spooler, not with real devices. A queue reports only that the system took the data, not whether anything was printed.
- **Drivers** are listed, not installed or updated. CUPS does not name the version of a driver.
- **Printers of a single person:** network printers that somebody has connected for his own account are invisible to the service. Set them up for the whole computer.
- **The Windows package** is needed for the printers of Windows. An agent built for plain .NET runs on Windows too, says so in `status` and reaches network printers only.
- **The program** is not offered for download by the server and does not update itself. Its messages and log are German.
- **Copied computers:** two machines with the same key are noticed when both run, and the one that is working stays. A copy that starts while the original is off, or cut off for more than ten seconds at that moment, takes over its place; the original is then refused until somebody connects one of them anew.
- **A large job on a slow line** holds up the other jobs of its printer while data arrives, however long it takes. Hold or cancel it to let them pass.
- **Computers that are no longer used** are deleted by the server only if a time is set for it, and only without printers.
- **After a restore** of a backup, a computer that was blocked after the backup is allowed again. Check them.
- **Linux package for arm64:** built, but nobody has run it yet.

## Web apps

- **Printing without the server:** a browser cannot send label data to a printer on its own computer without a program installed there. Web apps therefore always print through the server, also at a station. The printer needs an address the server or a computer with the [agent](agent.md) can reach.
- **No embedding in other pages:** the web interface refuses to be shown in a frame of another page. Other programs open a web app with a link that is valid once.
- **No installable program** for stations. A browser in full-screen or kiosk mode is enough.
- **Records** come from a table, one label row per record. Filters compare a column with one value; "greater than", "today" or filters over several tables need a view in the database.
- **The same value in several rows:** a scan cannot choose between them. The operator picks the row from the list; records with the same key and different content are refused.
- **CSV export and import** cover the members and their printers. Their own values and the web apps themselves are not part of the file.
- **Badges** are read by scanners that type like a keyboard. Readers with a driver of their own, such as NFC readers without keyboard emulation, do not work.

## Automation

- **Files and tables a template reads:** an automation prints with the rights of the account entered for it. Who may change the template of an automation therefore decides which files of the library it reads, as far as that account may read them. Give the automation an account with few rights, or use an approval workflow for its templates.
- **Tested with simulations:** printers, devices, the mail server and most database cases are simulated in the tests. Shares, scales, scanners and hosted mailboxes have not been tried on real systems.
- **Mailboxes** need a user name and a password. OAuth 2.0, which some hosted mail services require, is not available.
- **Files in the hidden work folder `.setzerei`** that Setzerei does not know are read as new inputs at the next start. Do not copy anything into it.
- **A file that never gets finished,** for example because a program keeps it open, holds back the files after it. The automation shows no error in this case; the files simply remain.
- **Deleting printed rows:** rows with errors remain in the table. If 1,000 of them stand before the new ones, no new rows are found until they are removed.
- **A rising number** misses rows that appear later with a smaller number. Use a flag if several programs or transactions write to the table.
- **Replies** may arrive twice after a failure, print jobs do not.
- **TCP inputs** have neither a key nor encryption. If all connections are in use, a quiet one is closed to make room; a transmission that begins in exactly this moment is lost, and a device that does not wait for an answer does not notice.
- **Keys of HTTP inputs** have no expiry date. A key belongs to one input, prints only what the account of the automation may print, and an expiry date would stop a running delivery without anybody at hand. Instead the form shows when the key was last used, and it can be changed with a transition period. An API client with an expiry date can print through the [print API](print-api.md) instead.
- **Texts of errors:** what the template says about a wrong value is stored in all languages. Exceptions, stored only in the default language of the server, are print jobs with more than 1,000 labels, errors when a template reads a database, and messages of the operating system or a database.
- **Numbers in text columns** of a database follow the setting *Numbers in the data*, as in files.
- **Links in watched folders** are recognised when the folder is opened. Whoever can write into the folder and swaps a folder for a link in the same moment is not reliably stopped; the rights of the account the server runs with are the limit in this case.
- **Printer commands of another system** are read with the import of Plakette. Texts that such a program sends as graphics are not readable as fields.

## Sign-in and data

- **LDAP:** Setzerei brings its own client. Sign-in with Kerberos or NTLM (single sign-on), references to other servers (referrals) and client certificates are not supported. In a forest with several domains, create one sign-in service per domain.
- **OpenID Connect:** there is no synchronisation and no sign-out triggered by the provider. If somebody is locked there, existing sessions and programs here end after the times in the settings.
- **Tested** against test servers of our own that speak LDAP and OpenID Connect, not against every product. *Test* and *Try sign-in* show at once whether yours works.
- **Permissions for single data connections** do not exist: whoever may save templates can read through every connection that is switched on, see [data-connections.md](data-connections.md#set-one-up).
- **Data connections:** tested automatically with SQLite, CSV, Excel and PostgreSQL. SQL Server, MySQL and ODBC use the drivers of Plakette and are not part of the tests here. Oracle and Access are not offered.
- **ODBC** cannot enforce encryption or read-only access itself. The data source and the rights of the account decide.
- **Windows sign-in to SQL Server** uses the account of the service, never that of the person who prints.

## History, reports and alerts

- **Search in printed values** reads the stored values of the chosen period. With many millions of labels a search over a long period takes a while; a filter for period, printer or template makes it fast.
- **Reports** use daily numbers in the time zone of the server. Changing the time zone does not move past days. A job counts on the day it was accepted, even if it is printed later; that is the day the history shows and filters by.
- **Archive files** stay on the server that wrote them and are not part of a backup. With several servers, use a shared folder or save the files yourself. Bringing an archive back leaves the daily numbers unchanged.
- **Mails and webhooks** are delivered at least once: if the server stops at the wrong moment, a message can arrive twice. Every webhook call carries its own id for that case.
- **Printer and queue alerts** are checked once a minute. Free space is that of the disk with the data folder; an archive folder on another disk is not watched.

## Printing

- **Unclear jobs:** network printers do not acknowledge single labels. If a transfer breaks after the first byte, nobody can know what was printed; the job stays unclear until a person decides.
- **Confirmation:** only printers with ZPL on a network connection are asked whether everything is printed. All others end with “sent”.
- **What “sent” and “printed” prove:** “sent” means that the computer of the printer took all data; the network does not tell whether the device has worked on them. “Printed” means that the device answered afterwards with an empty memory and was reachable the whole time. If it was away in between, or has another address now, the job stays “sent”. A device that is switched off and on again between two queries, unnoticed, can still count as printed. Counters inside the printers do not help: many devices only measure the length of the media.
- **A broken transfer** can leave half a label in the memory of a ZPL printer. Setzerei then clears this memory so that it does not mix with the next job. Earlier jobs that the printer had not confirmed yet become unclear at the same time.
- **Jobs without confirmation** keep the state “sent” even if a later fault clears the memory of the printer, because nobody can tell whether they were printed before.
- **Loaded media** are entered by hand. The warning on a label that does not fit is only as good as this entry; printing stays possible. Continuous media are compared by width only.
- **Counters** count on over several jobs only if they are shared variables or remember their last value, and only if they are printed on the label. Other counters start again with every job.
- **Setting a counter of a template back** on purpose works over the print API with `counterStarts`, not on the print page or in web apps: there, an earlier number is a reprint, as in Plakette.
- **Counters that start again with another value** (cartons per order) notice the change from one job to the next with the print API, automations and jobs with several records. Single jobs from the print page and web apps count on, as in Plakette. If such a counter has reached its limit, Setzerei refuses further labels for the same value (SET-6002), where Plakette starts again from the beginning.
- **Files with several labels:** the server previews and prints the first label of a file, and Plakette refuses to print the others through the server. The others are kept, and the file shows a warning. Store labels that are to be printed by the server as files of their own.
- **Preview of an old job:** it is drawn again from the template and the values. Dates and counters that remember their value may differ from the printed label. A reprint does not have this problem, it uses the stored data.
- **Two retention periods:** the history keeps a job for 730 days by default, the job itself is removed after 365 days, its values after 90 and its printer data after 30. A job that is only in the history can be read but no longer reprinted. All periods can be changed in the settings, under *Retention in the history* and *Retention for reprints*.
- **Redirection to a printer somebody may not see:** the pages of printers and queues say only that jobs go elsewhere. A job of one's own still names the printer that has the label, because somebody has to fetch it there.
- **A server that is stopped by force** while it transfers a job leaves this job unclear. The queue goes on as soon as the lock of the former process has expired, after about 30 seconds.
- **Single labels** can be reprinted from stored data only if the printer language separates them clearly. Otherwise the reprint has to be made anew.
- **LPR:** the sender uses any free port, not one of 721 to 731 as RFC 1179 asks. Print servers that insist on it refuse the job.
- **CUPS** (Linux) is reached through the printing part of Plakette. The tests use a replacement for it, not a real CUPS server.
- **File names on labels** (the path of the template) show the place in the library, not a path on the computer of the user. A server on Linux and Plakette itself, for a template of the server, print `/Shipping/Parcel.plakette`; a server on Windows prints the path with its drive (`C:\Shipping\Parcel.plakette`).

## User interface

- The translations into Spanish, French and Chinese have not been checked by native speakers. Messages on the console and in the log are German.
- The interface is tested with current versions of Chrome and Edge. Firefox and Safari should work, but are not part of the tests.
- Addresses inside the interface (`#/benutzer/…`) are German in every language, so that links work for everybody.

## Licences

`Svg.Custom`, a part that comes with Plakette, is under the Microsoft Public License (MS-PL). It is open source and may be passed on, but it is not one of the licences this project accepts for new parts. Nothing of it is changed here; its text is part of the notices.
