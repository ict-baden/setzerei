# Setzerei.Client

A .NET library for programs that work with a Setzerei server: sign in a device, browse the library, open and save templates with revisions and check-out, see the approval, print, get previews and follow changes. It targets `net10.0`, has no further dependencies and is meant for Plakette first. The package is not published yet; reference the project `src/Setzerei.Client`. Plakette contains a copy since 1.8.0. The library is maintained here and taken over by Plakette; a test compares both.

Whoever uses another language finds the same requests in [api-library.md](api-library.md), [api-approval.md](api-approval.md), [print-api.md](print-api.md) and [sign-in.md](sign-in.md#for-developers).

## Start

```csharp
using Setzerei.Client;

using var client = new SetzereiClient(new Uri("https://labels.example"), new SetzereiClientOptions
{
    Program = "Plakette",
    Version = "1.8.0",
    Tokens = new CredentialStore(),   // yours, see below
});

await client.RequireCompatibleAsync();

if (!await client.HasSignInAsync())
{
    await client.SignInAsync(prompt =>
    {
        ShowCode(prompt.Code);                       // the person compares it with the page
        if (!prompt.OtherHost || Ask(prompt.Link.Host)) OpenBrowser(prompt.Link);
        return Task.CompletedTask;
    }, cancellation);
}

ClientSession me = await client.SessionAsync();      // person, permissions, rules of the library
```

One client per server is enough. It can be used by several threads at the same time.

The address may be copied from the browser. Other computers are reached only over `https`; `AllowInsecure` lifts this for test setups. Redirects are not followed, so that no key ends up at another server.

## Sign-in

The program never sees the password. It shows a code, the person confirms it in the browser, and the device gets an access of its own with the rights of the person, but without the right to change accounts or the server. People end it in Setzerei under *My account*, administrators under *Users → Programs*.

The person types the password on the page the server names, so the client takes only `https` addresses (and `http` on the same computer), and both addresses must belong to the same host. Otherwise `SignInAsync` fails with `SetzereiErrors.SignInAddress`; usually the address in **Administration → Settings** is wrong. `OtherHost` says that the page is on another host than the one the program is connected to. That is normal for a server with several names, but show the address and ask before opening it.

`SignOutAsync` forgets the access first and then tells the server, so the device is signed out even if the server does not answer. A cancellation token limits the wait.

The client renews its keys by itself. Implement `ISetzereiTokenStore` to keep the sign-in between two starts, in the credential store of the operating system:

- `SaveAsync` must return only when the tokens are stored safely; the former ones are already used up.
- If several processes share the store, `LoadAsync` must always deliver the newest state. Then one process renews and the others find the result.

`SignInRequiredException` means: nobody is signed in, or the access was ended. The store is empty then; offer to sign in again.

Services without a person use an API client: `ApiKey = "stz_…"` instead of `Tokens`.

## Compatibility

`CompatibilityAsync` works without signing in.

| | |
|---|---|
| `Fit` | `Ok`, `ClientTooOld` or `ServerTooOld`. `RequireCompatibleAsync` throws `IncompatibleServerException` for the last two. |
| `ApiVersion`, `MinimumApiVersion` | the version of the interface the server speaks, and the oldest one it still understands. They change only when something breaks. |
| `Has("…")` | what the server can do: `changes`, `checkOut`, `conditions`, `deviceSignIn`, `expectedRevision`, `print`, `preview`, `reports`, `revisions`, `watch`, `webdav`. Hide what is missing. |
| `MinimumVersion`, `Message` | the oldest version of the program the administration allows, and its note |

New fields and values can appear at any time. The client ignores fields it does not know and reads unknown values as `Unknown`; treat those like “something else”.

## Library

```csharp
FolderTree tree = await client.Library.FoldersAsync();
Page<FileItem> page = await client.Library.FilesAsync(new FileQuery { FolderId = id, Sort = "name" });
await foreach (FileItem file in client.Library.AllFilesAsync(new FileQuery { Deep = true, Text = "text:caution width:>=100" })) { … }

FileDetail detail = await client.Library.FindAsync("Shipping/Parcel.plakette");
FileContent? content = await client.Library.DownloadAsync(detail.Id, known: hashOfMyCopy);   // null: my copy is current
```

Keep the `Id`, not the path: it stays when a file is renamed or moved.

**Editing with check-out**

```csharp
if (!detail.Can("checkOut")) Show(await client.DescribeAsync(detail.Actions["checkOut"]!));  // “Checked out by Greta since …”
await client.Library.CheckOutAsync(id);
await client.Library.SaveWorkingCopyAsync(id, bytes);          // as often as you like, only for this person
SaveResult saved = await client.Library.CheckInAsync(id, bytes, "Address changed");
await client.Library.DiscardAsync(id);                         // or give up
```

**Editing without check-out**

```csharp
SaveResult saved = await client.Library.SaveAsync(id, bytes, detail.Version, "Address changed");
```

If somebody else saved in the meantime, this fails with `SetzereiErrors.VersionConflict` and overwrites nothing. If `me.Library.CommentRequired` is set, ask for a comment before saving.

**Images and tables next to a template.** A template names them by a path relative to itself. To open it outside the server, load them into the same places first:

```csharp
foreach (TemplateReference file in await client.Library.ReferencesAsync(id))
    if (file is { Kind: "file", TargetId: { } target }) Store(file.Name, await client.Library.DownloadAsync(target));
```

Never leave your own folder when storing them: check the resulting path.

New files: `UploadAsync(folderId, "Parcel.plakette", bytes, UploadConflict.Error)`; with `path: "Images/Logos"` into a subfolder, which is created if it is missing.

**Tidying up:** `RenameAsync`, `MoveAsync`, `DeleteAsync` (into the recycle bin) and `RollbackAsync` (an older revision becomes the newest one). Renaming and deleting take the `Version` you have seen and fail with `SetzereiErrors.VersionConflict` if the file has changed since. `MoveAsync` gives the file a number if its name is taken at the target.

## Link into the program

*Open in Plakette* on the page of a template hands this address to the operating system:

```
plakette:open?server=https%3A%2F%2Flabels.example&file=01a2a7d2cc007849859720610d0fb991
```

`server` is the public address of the server, or the one in the browser if none is entered; `file` is the `Id` for `FileAsync`. Both are percent-encoded. The link carries no key, no name and no path.

Any web page and any mail can contain such a link, so a program treats it as foreign input: take only these two values and check both, open only servers that are already set up, ask before adding another one, and never sign in, change or print because of a link. Setzerei offers the link only for `https`, and for `http` on the same computer.

## Approval

```csharp
FileApproval approval = await client.Approval.GetAsync(id);
if (approval.Draft is { } draft)
    foreach (Transition t in draft.Transitions.Where(t => t.Refusal is null && !t.Signature)) Offer(t.Name);
await client.Approval.MoveAsync(id, approval.Draft!, transition.To, comment);
```

Transitions with a signature need a password and therefore the browser: `client.PageOf(file)`.

## Printing

```csharp
IReadOnlyList<PrinterItem> printers = await client.Printing.PrintersAsync(widthMm: 100, heightMm: 50);
PrintForm form = await client.Printing.FormAsync(id);
byte[] png = await client.Printing.PreviewAsync(id, values);
PrintJob job = await client.Printing.PrintAsync(
    new PrintOrder { Template = id, Printer = printers[0].Id, Values = values, Quantity = 10 },
    key: "delivery-4711-1", wait: TimeSpan.FromSeconds(20));
```

Only approved revisions are printed. Set `ExpectedRevisionId` to the id of the revision the person sees, and another one is never printed instead (`SetzereiErrors.RevisionChanged`); older servers do not know the field, so set it only if `Has("expectedRevision")`.

With the same `key` a job is printed once within 24 hours, so the client repeats the request by itself, up to twice, when the connection breaks or a proxy answers 502, 503 or 504. Without a key it makes one for each call. `Unclear` means that somebody has to look at the printer; never print such a job again by yourself.

If there is still no answer, `PrintUnansweredException` comes: the server may have accepted the job. Repeat it only with the same key, `PrintKey` of the exception; a new key could print twice.

```csharp
try { job = await client.Printing.PrintAsync(order, wait: TimeSpan.FromSeconds(20)); }
catch (PrintUnansweredException open) { Remember(order, open.PrintKey); }        // later: PrintAsync(order, open.PrintKey)
```

Cancelling the call leaves it open too. A key of your own, such as the number of the document, helps there and also survives a crash of the program. Behind a reverse proxy, allow answers more time than the 60 seconds a program may wait, see the example for nginx in [network-drive.md](network-drive.md#behind-a-reverse-proxy).

## Changes

```csharp
LibraryChanges now = await client.Library.ChangesAsync();      // 1. the position
await LoadEverythingAsync();                                   // 2. the content
await foreach (LibraryChanges changes in client.Library.WatchAsync(now.Next, ct: ct))
{
    Apply(changes.Items);
    Remember(changes.Next);                                    // go on from here after a restart
}
```

A change names the file or folder, what happened and whether the person can still see it (`Available`). What happens to a folder affects everything below it. Positions are kept for 30 days; afterwards, or when a backup of the server was restored, the answer is `SetzereiErrors.ChangesGone`: start again with step 1.

What a person watches is under `client.Watches`. They see the same news in the browser.

## Errors

| | |
|---|---|
| `SetzereiException` | The server refused. `Message` is a sentence for the person in the language of `SetzereiClientOptions.Language`. Decide by `Code`, see `SetzereiErrors` and [error-codes.md](error-codes.md). `Fields` names wrong entries, `RetryAfter` how long to wait. |
| `SignInRequiredException` | sign in again |
| `IncompatibleServerException` | program and server do not fit |
| `PrintUnansweredException` | It is open whether a print job was accepted. Repeat it only with the same key, `PrintKey`. |
| `HttpRequestException` | the server cannot be reached or did not answer in time |

Apart from printing and an expired key, nothing is repeated by itself.
