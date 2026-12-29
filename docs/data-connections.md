# Variables, data connections and replacements

Three things that labels share, under **Data** in the interface.

## Variables

Global variables and counters live in the database of the server, so that all workplaces, automations and programs count together. They have the same properties as in Plakette: a fixed value or a counter with step, repetition, limits, padding, letters or own characters, restart by date, prefix and suffix. A template uses them by name.

- **Numbers are never given twice.** They are reserved in the database before a label is printed. If a job fails afterwards, its numbers are lost: gaps are possible, duplicates are not.
- **Only counters on the label count.** A counter that a template mentions but does not print keeps its number.
- **History:** every change of a value is recorded with the time, the person or program and the number of labels, for 180 days by default (**Settings → Global variables**). Changes by hand, of rules and imports are in the audit log as well.
- **Exchange with Plakette:** *Import* reads the file `global-variables.json` of a workplace and shows first what would happen. Existing variables are kept unless you choose otherwise, and even then their current values stay by default, so that no number is printed again. *Export* writes the same format. A counter that has given its last number is exchanged with Plakette 1.7 and later as such (`"repeatState": -1`); older versions read it as if the last number were still free.
- **Moving from workplaces to the server:** import the file, then stop using the counter at the workplace. Two places that count the same series separately will print duplicates.

Programs take numbers with `POST /api/v1/variables/draw` `{ "variables": ["SerialNumber"], "count": 25 }`. All named variables advance together or not at all. The answer has the state before and after and the finished values. A repeated request takes new numbers. Permission: *Print*, *Print from the desktop* or *Manage variables*.

## Data connections

Databases and files that templates read. Templates only reach what an administrator has entered here (`variables.connections`), and templates only read. A template refers to a connection by its **name**; server, account and password never come from the template.

| Kind | Notes |
|---|---|
| SQL Server | Also Azure SQL. Password, or the Windows account of the server service (*Account of the server service*). Instance as `server\instance`, or a port. |
| PostgreSQL | From version 12. |
| MySQL | Also MariaDB. |
| ODBC | A system DSN on the server. On Linux with unixODBC and the driver of the database. The connection string is not editable here, because a driver accepts any target in it. |
| SQLite, CSV, Excel | A file of the template library, never a path on the server. The connection follows the file if it is moved, and always reads the current version. 64 MB at most (setting). |

### Set one up

1. In the database, create an account that may **only read**, and only the tables or views that labels need. Setzerei opens every connection for reading, refuses statements that write and rolls back every transaction, but the rights of the account are the real limit. For SQL Server:

   ```sql
   CREATE LOGIN labels_read WITH PASSWORD = '…';
   CREATE USER labels_read FOR LOGIN labels_read;
   GRANT SELECT ON dbo.Orders TO labels_read;
   ```

2. **Data → Data connections → New data connection**, choose the kind. The name has to be exactly the name of the database in the template.
3. *Test* works before saving. *Tables and sample data* shows what a template would receive.

**Encryption** is required to other computers, and the certificate is checked, including the name. For a database with a certificate of your own authority, add the authority to the certificate store of the server. *Allow connection without encryption* is only meant for old servers in your own network.

**Own SQL queries** in a template are refused unless the connection allows them. If allowed, whoever may design templates can read everything the account may read. Setzerei refuses statements that are known to write or to reach files and other servers, but no such list is complete, and functions of the database can do more than read tables. So allow queries only with an account that has nothing but `SELECT` on the tables needed: no administrator, no owner of the database, and in PostgreSQL no member of `pg_read_server_files`, `pg_write_server_files` or `pg_execute_server_program`.

**Who can use a connection:** there are no permissions for single connections. Whoever may save templates in any folder can use every connection that is switched on in a template, by its name, and so read the tables its account may read. Whoever may print or preview the template sees the values on the label. So give every connection an account that sees only what may appear on labels, and switch off connections that are not needed.

**Name resolution, firewall:** the server connects, not the browser and not the workplace.

### Writing

Templates only ever read. An automation that marks or deletes printed rows or enters results needs *Automations may write here* at the connection, which only somebody with the right to manage connections can turn on. It then changes only the table named in the automation, by its key column, with values as parameters; free SQL is not possible. The account in the database needs the matching rights in addition:

```sql
GRANT SELECT, UPDATE (Printed) ON dbo.ShippingLabels TO labels;
```

Use a connection of its own for this, so that the one for templates can keep an account that only reads. Files of the library (SQLite, CSV, Excel) cannot be written. How automations use tables is described in [automation.md](automation.md#database).

### Environments

A connection can have one target for all environments and others for *Production*, *Test* and *Development*. The environment of the server (**Settings**) decides. So the same template prints with test data on the test server, without a change. If the connection has neither a matching nor a general target, the template does not print (`variables.connectionNoTarget`), rather than using the wrong data.

### Passwords

Passwords are encrypted with the master key and never shown again, not even to administrators, and not in the audit log. If you change the server, port or account of a target, the password has to be entered again; so nobody can send a stored password to another computer.

If several connections share an account, use a replacement table with the purpose *Data connections*: search text for example `%erp-password%`, replacement the password. In the connection enter `%erp-password%`. The texts of such a table are encrypted, and all connections change at once. It applies to server, database, data source, user name, password and parameters.

A password that is stored in the connection itself belongs to the server, port, data source and account it was entered for, after all replacements. If a replacement table later leads the connection somewhere else, it stops with SET-6026 until somebody with the right to manage connections enters the password again. So the right to maintain replacements is not enough to send a stored password to another computer.

## Replacements

Tables that turn one text into another. With the purpose *Values* automations use them, for example to turn the printer names of a business system into those of Setzerei. The whole value or every occurrence is replaced, with or without regard to case. Occurrences are replaced entry by entry, in the order of the table. A value that does not match stays as it is. Rows can be pasted from a spreadsheet; *Try out* shows the result.

If a table is missing or switched off, the automation stops with an error (`variables.replacementsUnknown`) instead of printing with the wrong value.
