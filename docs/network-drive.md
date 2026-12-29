# Network drive

The library can be opened as a drive. Plakette and every other program then open and save templates there like in any folder, without downloading and uploading. The drive is WebDAV (RFC 4918, classes 1 and 2) under `https://<server>/dav/`; it needs no software on the computer.

Versions of Plakette with a server connection do not need the drive: *Open in Plakette* on the page of a template starts them directly, see [client.md](client.md#link-into-the-program). *Open over the network drive* in the menu of a template shows its address on the drive.

People find the steps for their computer under **Connect programs** (`#/verbinden`): address, access for the device, instructions for Windows, macOS and Linux, and what the server refused.

## Setting up

1. **HTTPS.** The drive answers only over HTTPS or on the server itself. Behind a reverse proxy the proxy has to pass on `X-Forwarded-Proto` and the methods of WebDAV, see [below](#behind-a-reverse-proxy).
2. **Permission.** *Connect desktop programs* (`client.connect`). The built-in roles designer, reviewer, approver and operator have it.
3. **Settings → Network drive.** The drive is on by default and can be switched off there. *Combine saves* sets for how many minutes saves of the same person on the same device become one revision; 0 keeps every one.
4. **Settings → Device access.** When an unused access ends (90 days) and when every access ends (365 days). Every access ends at some point; the longest time is 3650 days.

## Access for each device

A person creates an access for each device in the browser and gets a password that is shown once. It works with their user name and only for the drive, never for the web interface or the API. The server stores only a hash. Wrong passwords are slowed down per network address, with the number of attempts per minute from the settings of the sign-in; accounts are not locked by them, because the password of the account does not work here.

An access has the current rights of the person. Changes to roles take effect at once, locked accounts lose access at once. People end their own accesses under *Connect programs*, administrators those of others under *Users → Devices on the network drive*. Both are in the audit log, and so are refused sign-ins (`session.denied`), at most once in ten minutes for each address and reason.

## What happens on the drive

| In the program | In the library |
|---|---|
| Save | A new revision, checked by the same rules as an upload. Saving the same content changes nothing. |
| Save again shortly afterwards | The revision of a moment ago is replaced if it came from the same person and device, nobody approved, checked or printed it and the time of *Combine saves* has not passed. The audit log lists every save. |
| Open for editing (lock) | The file is checked out for the person. Others see who has it. Unlocking checks it in. |
| Rename, move, create a folder | The same in the library. A folder cannot be renamed or moved while somebody has a file in it open or checked out: programs know only paths and would lose what they save. |
| Delete | To the recycle bin. If a file with the same name appears within 15 minutes, as some programs save, it comes back as a new revision instead of a second file. |
| Copy, or move over another file | A new file with a revision of its own, or a new revision of the other file |

**Approval** applies unchanged. Without the right to see drafts, only approved revisions appear. A template that is being checked cannot be saved, deleted or renamed. Saving over an approved template starts a new draft, also with programs that delete the original first and whose user may not delete it. Without the right to manage its folder, nobody can copy or move a draft to a folder without approval, neither directly nor over an existing file or through a helper file.

**Files from another server.** What a [sync](environments.md) fetched and protects can be opened and copied, but not changed here. Locking, saving, renaming, deleting and new folders inside are refused (423), and *Connect programs* names the server the file has to be changed on.

**Saving through helper files.** Many programs write a helper file, rename the original, and move the helper into its place. The server recognises this: helper files (`*.tmp`, `~$…`, `.~lock…`, `._…`, `.DS_Store`, folders for safe saving on macOS and others) never reach the library. They stay with the person who wrote them for at most 24 hours, and the last step becomes one revision of the original file. A program that puts the original aside and never brings it back changes nothing: after 10 minutes the file is there again.

**Recycle bin.** File managers on Linux like to create a recycle bin of their own on a drive (`.Trash-1000`). The server refuses that; they then delete directly, and the file is in the recycle bin of the library.

**If a comment is required** for new revisions, a program cannot ask for one. The file stays checked out with the saved state, and *Connect programs* shows it for checking in with a comment.

**Refused saves.** Programs often show only “cannot save”. The page *Connect programs* lists what was refused in the last days and why.

## Computers

| | |
|---|---|
| Windows | *Map network drive* in File Explorer. The service *WebClient* has to run; on Windows Server it belongs to the feature *WebDAV Redirector*. Windows sends the password only over HTTPS. It opens files up to 50 MB unless `FileSizeLimitInBytes` under `HKLM\SYSTEM\CurrentControlSet\Services\WebClient\Parameters` is raised. |
| macOS | *Go → Connect to Server* in the Finder with the `https://` address. |
| Linux | GNOME: `davs://…` under *Other locations*. KDE: `webdavs://…`. Without a desktop: `davfs2` or `rclone`. |

The certificate has to be trusted by the computer, not only by the browser.

## Behind a reverse proxy

Let through the methods `OPTIONS PROPFIND PROPPATCH MKCOL COPY MOVE LOCK UNLOCK` and the headers `Depth`, `Destination`, `If`, `Lock-Token`, `Overwrite` and `Timeout`. Do not change paths: the drive has to be at `/dav/` of the public address. nginx, for example:

```nginx
location / {
    proxy_pass http://127.0.0.1:9320;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $remote_addr;
    proxy_set_header X-Forwarded-Proto $scheme;
    client_max_body_size 100m;
    proxy_request_buffering off;
    proxy_read_timeout 120s;
}
```

The last line is for programs that print through the same address: they may wait up to 60 seconds for the result, and nginx gives up after 60 seconds by itself. See [Printing](client.md#printing).

## For developers

- `PROPFIND` with `Depth` 0 and 1; `infinity` is refused with `propfind-finite-depth`, as the RFC allows. `allprop`, `propname` and `prop` with `getcontentlength`, `getcontenttype`, `getetag`, `getlastmodified`, `creationdate`, `displayname`, `resourcetype`, `supportedlock` and `lockdiscovery`.
- `GET` with ranges and `If-None-Match`; `PUT`, `DELETE`, `COPY`, `MOVE` with `If`, `If-Match` and `If-None-Match`.
- Exclusive write locks with depth 0, from one minute to one hour. A lock on a name that does not exist yet reserves it.
- Requests from web pages are refused (`Sec-Fetch-Site`, `Origin`), and an address opened in the browser leads to *Connect programs*. The `fetch` of Node.js works if it sends the user name and password with the first request.
- Errors carry the code of Setzerei: `<D:error xmlns:D="DAV:"><S:message xmlns:S="urn:setzerei" code="SET-8004">…</S:message></D:error>`.
- Programs written for Setzerei should use the [API](client.md) instead. It knows revisions, comments and approval.
