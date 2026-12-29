# Error codes

Every error of the API has the same form:

```json
{
  "error": {
    "code": "SET-1003",
    "key": "common.invalid",
    "args": {},
    "message": "Please check the marked entries.",
    "fields": { "admin.userName": [{ "key": "common.required", "args": {}, "message": "Please fill in" }] },
    "requestId": "0HNR0K67LO3J8"
  }
}
```

- `code` is stable and never reused. Programs decide by it, not by the HTTP status alone.
- `key` is the key of the translated message in `wwwroot/i18n`; `args` holds the values for its placeholders.
- `message` is the same as a sentence, in the language of `Accept-Language`, for programs without texts of their own. Its wording may change at any time.
- `fields` appears with SET-1003. Paths use the names of the request, with dots between levels.
- `requestId` also stands in the log next to unexpected errors.

## Ranges

| Range | Area |
|---|---|
| 1000-1999 | General, sign-in, accounts, audit log |
| 2000-2499 | Library |
| 2500-2999 | Approval |
| 3000-3499 | Printers |
| 3500-3999 | Printing |
| 4000-4999 | History and reports |
| 5000-5999 | Web apps |
| 6000-6999 | Variables and automation |
| 7000-7499 | Operations |
| 7500-7599 | Sync between servers and import |
| 7600-7999 | Operations |
| 8000-8999 | Programs and network drive |

SET-1900 to SET-1919 are reserved for the browser: the user interface uses them for failures that never reached the
server, such as a lost connection. The server does not send them.

## Codes

A test compares this table with the code. New codes are declared next to the module that uses them (see
[development.md](development.md)).

| Code | Status | Key | Meaning |
|---|---|---|---|
| SET-1000 | 500 | `common.internal` | The server hit an unexpected error. The log contains the details under the request id. |
| SET-1001 | 400 | `common.badRequest` | The request is malformed: invalid JSON, an unknown query parameter or a value of the wrong type. `args.name` names the parameter if it is known. |
| SET-1002 | 503 | `common.unavailable` | The database cannot be reached at the moment. Trying again later is safe. |
| SET-1003 | 422 | `common.invalid` | At least one field is invalid. `fields` lists the reasons per field path. |
| SET-1004 | 404 | `common.notFound` | The object does not exist, or the caller may not know that it exists. |
| SET-1005 | 409 | `common.changed` | Somebody else changed the object in the meantime. Read it again and repeat the change. |
| SET-1006 | 409 | `common.nameTaken` | The name is already in use. Upper and lower case and extra spaces make no difference. |
| SET-1007 | 428 | `common.versionRequired` | Changing an object needs the version it was read with, as `If-Match` or as `version`. |
| SET-1008 | 429 | `common.tooManyRequests` | Too many attempts or requests. `Retry-After` gives the wait in seconds. |
| SET-1009 | 503 | `common.setupRequired` | The server has not been set up yet. Only the setup endpoints answer. |
| SET-1010 | 401 | `security.signInRequired` | Not signed in, or the session has ended. |
| SET-1011 | 403 | `common.forbidden` | The caller lacks a permission. `args.permission` names it. |
| SET-1012 | 403 | `security.passwordChangeRequired` | The password has to be changed before anything else. |
| SET-1013 | 403 | `common.crossSite` | A writing browser request without the header `X-Setzerei: 1` or from a foreign origin. |
| SET-1014 | 401 | `security.invalidCredentials` | Sign-in refused. The answer never says whether the name, the password or the state of the account was the reason; the audit log does. |
| SET-1015 | 413 | `common.tooLarge` | The request body is larger than this endpoint accepts. |
| SET-1016 | 405 | `common.notAllowed` | The address exists, but not with this HTTP method. |
| SET-1017 | 415 | `common.unsupportedMedia` | The body has the wrong content type; JSON endpoints expect `application/json`. |
| SET-1018 | 409 | `common.inUse` | The object is still in use elsewhere and cannot be deleted. |
| SET-1019 | 400 | `common.unknownHost` | The request names a host (`args.host`) that does not belong to this server. Enter the name in `allowedHosts` or as the public address, see [installation.md](installation.md#host-names). |
| SET-1020 | 403 | `security.setupCodeWrong` | The setup code is wrong. The file `einrichtungscode.txt` in the data folder contains the current one. |
| SET-1021 | 409 | `security.setupDone` | The server is already set up. |
| SET-1030 | 409 | `security.lastAdministrator` | The change would leave the server without an active administrator with a local account. Accounts of sign-in providers do not count. |
| SET-1031 | 409 | `security.notYourself` | Nobody may lock, disable or delete their own account, or set its password without knowing the present one. |
| SET-1032 | 403 | `security.cannotGrant` | Nobody can grant or take away more rights than they have themselves. |
| SET-1033 | 409 | `security.roleBuiltIn` | Built-in roles can be changed but not deleted. |
| SET-1034 | 409 | `security.administratorFixed` | The rights and the state of the administrator role are fixed. |
| SET-1035 | 409 | `security.externalAccount` | The account comes from an external directory, which manages this property. |
| SET-1036 | 409 | `security.externalGroup` | Membership in this group comes from an external directory. |
| SET-1040 | 401 | `security.apiKeyInvalid` | The API key is unknown, expired, disabled or not allowed from this address. The audit log gives the reason. |
| SET-1041 | 409 | `security.tooManyKeys` | The API client already has the largest number of keys. |
| SET-1042 | 403 | `security.programDenied` | The user refused the sign-in of the program, or the account has been locked in the meantime. |
| SET-1043 | 410 | `security.programExpired` | The device code is unknown, used or older than ten minutes. |
| SET-1044 | 401 | `security.programSignInRequired` | The token of the program is unknown, expired or revoked. With an expired access token, use `POST /client/refresh`; if that answers the same, sign in again. |
| SET-1045 | 404 | `security.programCodeUnknown` | No program is waiting with this code. |
| SET-1046 | 403 | `security.programsDisabled` | Signing in from programs is switched off (setting `security.programs`). |
| SET-1047 | 403 | `security.otherIdentity` | A different person signed in at the provider to confirm an action. |
| SET-1048 | 401 | `security.deviceKeyInvalid` | User name or device password of the network drive are wrong, or the access has ended. The password of the account does not work there. |
| SET-1049 | 409 | `security.tooManyDevices` | The person already has `args.max` devices. End one that is no longer used. |
| SET-1050 | 503 | `security.providerUnavailable` | The external sign-in provider cannot be reached. |
| SET-1051 | 403 | `security.noAccount` | The external sign-in worked, but there is no account and none may be created. |
| SET-1052 | 409 | `security.accountConflict` | A different account with the same user name already exists. |
| SET-1053 | 409 | `security.reauthenticationUnsupported` | This kind of sign-in offers no way to confirm an action with a password. |
| SET-1054 | 400 | `security.externalSignInFailed` | The external sign-in was cancelled, has expired or returned something invalid. |
| SET-1055 | 409 | `security.browserOnly` | The function needs a browser session and is not available to API clients and programs. |
| SET-1056 | 403 | `security.tooManyGroups` | The provider sent a reference instead of the list of groups. See [Sign-in](sign-in.md). |
| SET-1057 | 409 | `security.syncImplausible` | Comparing with the directory would have locked most accounts and was stopped. |
| SET-1058 | 409 | `security.syncRunning` | The directory is being compared at the moment. |
| SET-1059 | 409 | `security.providerInUse` | Accounts still belong to the sign-in provider. |
| SET-1060 | 409 | `audit.verifyRunning` | The audit log is already being verified. |
| SET-1061 | 403 | `security.limitedSession` | The session only reaches web apps, for example at a shared device. Sign in with a password for everything else. |
| SET-2001 | 409 | `library.checkedOut` | Somebody else has checked out the file. `args.owner` and `args.since` say who and since when. |
| SET-2002 | 409 | `library.notCheckedOut` | The action needs a file the caller has checked out. |
| SET-2003 | 409 | `library.retired` | The template is retired: not printable, and visible only to those who may see drafts. |
| SET-2004 | 409 | `library.notPublished` | No revision of the file is published. Where a workflow applies, SET-2502 or SET-2503 says why. |
| SET-2005 | 404 | `library.revisionNotFound` | The file has no such revision, or nothing saved as a working copy. |
| SET-2006 | 403 | `library.draftsForbidden` | The revision is a draft, and the caller may not read drafts in this folder. |
| SET-2007 | 409 | `library.folderBlocked` | Something inside the folder prevents the action: files checked out by others or approved (`args.files`, `args.count`) or a subfolder the caller may not change. |
| SET-2008 | 403 | `library.deletePublishedForbidden` | The file has an approved revision. Deleting it needs `library.deletePublished`. |
| SET-2010 | 422 | `library.typeNotAllowed` | Files with this extension are not accepted (setting `library.general`). |
| SET-2011 | 413 | `library.fileTooLarge` | The file is larger than allowed. `args.max` is the limit in megabytes. |
| SET-2012 | 422 | `library.templateBlocked` | The template tries to reach something outside the library or exceeds a limit. `fields.template` lists all reasons, also when a file is uploaded, checked in or replaced. |
| SET-2013 | 422 | `library.templateInvalid` | The template or a value cannot be used. Reasons are in `fields.template` and `fields["values.<name>"]`. |
| SET-2014 | 409 | `library.notATemplate` | The action needs a template, or two files of the same kind. |
| SET-2015 | 409 | `library.targetInside` | A folder cannot be moved or copied into itself. |
| SET-2016 | 409 | `library.targetSame` | The file or folder is already there. |
| SET-2017 | 409 | `library.originMissing` | The folder the entry was deleted from is gone. Restore it with `targetFolderId`. |
| SET-2018 | 409 | `library.noPreview` | There is no image of this kind of file. |
| SET-2019 | 503 | `library.timedOut` | Drawing took too long or all places were taken. |
| SET-2020 | 413 | `library.tooMuch` | Too many files in one request. `args.max` is the limit. |
| SET-2021 | 409 | `library.tooDeep` | Folders would be nested too deeply. |
| SET-2022 | 409 | `library.copyIncomplete` | The folder was copied, but some files in it could not be. `args.files` names up to 20 of them. |
| SET-2023 | 403 | `library.printerCommandsForbidden` | The template contains new or changed commands that go to the printer unchecked. Storing them needs the permission `print.raw`. |
| SET-2024 | 410 | `library.changesGone` | The position is too old, or the database was restored since. Read the library again and start from the present position. |
| SET-2501 | 409 | `approval.inReview` | The revision is being reviewed (`args.step`) and cannot be changed. |
| SET-2502 | 409 | `approval.notReleased` | The revision has not been approved and cannot be printed. |
| SET-2503 | 409 | `approval.withdrawn` | The approval has been withdrawn; the template cannot be printed. |
| SET-2504 | 409 | `approval.superseded` | A newer approved revision has replaced this one. |
| SET-2510 | 409 | `approval.workflowInUse` | Folders (`args.folders`, `args.names`) or files (`args.files`) still use the workflow. |
| SET-2511 | 409 | `approval.stepInUse` | Files are still in a step that is to be removed. Repeat the request with `replacements`. |
| SET-2512 | 409 | `approval.builtInWorkflow` | Built-in workflows can be changed but not deleted. |
| SET-2520 | 403 | `approval.roleMissing` | The caller lacks the role for this transition. |
| SET-2521 | 403 | `approval.otherPerson` | Four-eyes rule: somebody who has not taken part has to decide. |
| SET-2522 | 409 | `approval.stateChanged` | The revision is no longer in the step the caller saw, or its workflow has changed. |
| SET-2523 | 409 | `approval.noTransition` | The workflow has no such transition from the present step. |
| SET-2524 | 409 | `approval.signatureRequired` | The step needs a signature. `args.method` says how: `password` or `redirect`. |
| SET-2525 | 403 | `approval.signatureFailed` | The password is wrong, or the confirmation is missing, used or expired. |
| SET-2526 | 403 | `approval.personRequired` | A signature needs a person; API clients cannot sign. |
| SET-2527 | 409 | `approval.workflowChanged` | The workflow has changed since the caller read it (`workflowVersion`). Nothing was signed; read the statement again. |
| SET-2528 | 409 | `approval.filesChanged` | Images or data of the template were replaced since the caller looked at them (`filesStamp`). Read `GET /approval/revisions/{id}/files` again. |
| SET-2530 | 409 | `approval.leaveForbidden` | A draft leaves a folder with a workflow only through somebody with `manage` there. |
| SET-2531 | 409 | `approval.enterForbidden` | An approved file enters a folder with another workflow only through somebody with `manage` there. |
| SET-2532 | 409 | `approval.settingForbidden` | A folder has an approval setting of its own that differs from the workflow at the target (`args.workflow`). Only somebody with `manage` there can move it. |
| SET-2533 | 409 | `approval.copyForbidden` | A draft is copied into a folder without a workflow only by somebody with `manage` in its present folder. |
| SET-3001 | 409 | `printers.inUse` | Other printers still need this one: as a member of a pool or as the target of a redirection. `args.names` lists those the caller may see, `args.count` counts all. |
| SET-3002 | 409 | `printers.groupNotEmpty` | The printer group contains printers (`args.printers`), computers (`args.computers`) or subgroups (`args.groups`). `moveContents=true` moves them to the parent group and deletes the group. |
| SET-3003 | 409 | `printers.profileInUse` | Printers still use this print profile: `args.count`, `args.names`. |
| SET-3004 | 409 | `printers.addressTaken` | Another printer already uses this connection and address. `args.name` names it if the caller may see it (`args.known`). |
| SET-3005 | 409 | `printers.noQueue` | A pool has no queue of its own and can be neither held nor redirected. |
| SET-3006 | 409 | `printers.incompatible` | The change of language or resolution does not fit the pool or the redirection this printer belongs to. |
| SET-3010 | 422 | `printers.networkNotAllowed` | An administrator has not cleared this network for searching. |
| SET-3011 | 409 | `printers.discoveryRunning` | A search is already running on this server. |
| SET-3020 | 409 | `printers.busy` | The connection to the device did not become free in time, for example because it is printing. |
| SET-3030 | 422 | `printers.importUnreadable` | The CSV text cannot be read. `fields.text` gives the reason. |
| SET-3100 | 401 | `computers.keyInvalid` | An agent called with a key the server does not know, for example because the computer was deleted or connected again. |
| SET-3101 | 403 | `computers.blocked` | The computer is blocked. |
| SET-3102 | 409 | `computers.inUseElsewhere` | Another computer is using the same key. Every computer needs a connection of its own. |
| SET-3103 | 404 | `computers.codeUnknown` | The one-time code does not exist, has expired or was used before. |
| SET-3104 | 426 | `computers.agentOutdated` | Agent and server have no version of the protocol in common. `args.oldest` and `args.newest` name what the server speaks, `args.server` its version. |
| SET-3105 | 409 | `computers.hasPrinters` | Printers are still set up at this computer: `args.count`, `args.names`. |
| SET-3106 | 409 | `computers.siteInUse` | Computers still belong to this site: `args.count`, `args.names`. |
| SET-3107 | 409 | `computers.offline` | The computer `args.computer` is not connected. |
| SET-3108 | 504 | `computers.noAnswer` | The computer `args.computer` did not answer in time. |
| SET-3109 | 409 | `computers.locked` | The computer is blocked and gets no one-time code until it is unblocked. |
| SET-3110 | 409 | `computers.stillConnected` | A connected computer is not deleted; stop its agent or block it first: `args.computer`. |
| SET-3500 | 409 | `printing.printerDisabled` | The printer is out of service. |
| SET-3501 | 409 | `printing.automationBlocked` | The printer accepts no jobs from automation. |
| SET-3502 | 409 | `printing.groupEmpty` | The printer pool has no member on which the caller may print. |
| SET-3503 | 409 | `printing.keyReused` | The same `Idempotency-Key` was used with other content within 24 hours. |
| SET-3504 | 409 | `printing.wrongState` | The state of the job does not allow this action any more. |
| SET-3505 | 409 | `printing.incompatible` | Printer data in this language or resolution does not fit the chosen printer. |
| SET-3506 | 409 | `printing.dataExpired` | The stored printer data was deleted after its retention time. |
| SET-3507 | 409 | `printing.valuesExpired` | The stored values were deleted after their retention time. |
| SET-3508 | 409 | `printing.labelsInseparable` | Single labels cannot be taken out of this printer data. Reprint all of them or regenerate. |
| SET-3509 | 409 | `printing.rawNotRegenerable` | The job consisted of finished printer data and cannot be made anew. |
| SET-3510 | 409 | `printing.templateGone` | The template was deleted or is in the recycle bin. |
| SET-3511 | 400 | `printing.commandFile` | The body (JSON, CSV or XML) cannot be read; `args.message` says where. |
| SET-3512 | 422 | `printing.printToFile` | Printing into a file is not allowed on the server. |
| SET-3513 | 422 | `printing.tooLarge` | The printer data is larger than allowed. |
| SET-3514 | 422 | `printing.tooSlow` | Creating the printer data took too long. |
| SET-3515 | 422 | `printing.notZpl` | The template does not print in ZPL. |
| SET-3516 | 409 | `printing.controlUnavailable` | Queues cannot be held here. |
| SET-3517 | 422 | `printing.jobCount` | The body contains too many jobs, or none. |
| SET-3518 | 409 | `printing.revisionChanged` | Another revision than the one named in `expectedRevisionId` would be printed (`args.revision`). Nothing was accepted. |
| SET-3550 | 503 | `printing.refused` | At a job: the printer refuses the connection. |
| SET-3551 | 503 | `printing.noAnswer` | At a job: the printer does not answer. |
| SET-3552 | 503 | `printing.hostNotFound` | At a job: the host name of the printer is unknown. |
| SET-3553 | 503 | `printing.connectionFailed` | At a job: the connection failed for another reason. |
| SET-3554 | 503 | `printing.certificateMismatch` | At a job: the certificate of the printer is not the stored one. |
| SET-3555 | 503 | `printing.addressInvalid` | At a job: the address of the printer is invalid. |
| SET-3556 | 503 | `printing.queueRefused` | At a job: the LPD service at the target refused the job. |
| SET-3557 | 503 | `printing.systemQueue` | At a job: the queue of the operating system did not accept the job. |
| SET-3558 | 503 | `printing.connectionUnsupported` | At a job: this kind of connection is not supported here. |
| SET-3559 | 503 | `printing.notReady` | At a job: the printer reports an error such as missing paper. |
| SET-3560 | 503 | `printing.interrupted` | At a job: the transfer broke in the middle. The job is `unclear`. |
| SET-3561 | 503 | `printing.resetAfterSend` | At a job: everything was sent, but the printer reset the connection. The job is `unclear`. |
| SET-3562 | 503 | `printing.senderLost` | At a job: the server stopped during the transfer. The job is `unclear`. |
| SET-3563 | 503 | `printing.restored` | At a job: held because a backup was restored. |
| SET-3564 | 503 | `printing.printerGone` | At a job: the printer was deleted. |
| SET-3565 | 503 | `printing.redirectIncompatible` | At a job: the printer is redirected to one that the printer data does not fit. |
| SET-3566 | 503 | `printing.confirmedNotPrinted` | At a job: a person entered the job as not printed. |
| SET-3567 | 503 | `printing.dataMissing` | At a job: the printer data is missing in the store. |
| SET-3568 | 503 | `printing.sendFailed` | At a job: unexpected error while sending; details are in the log. |
| SET-3569 | 503 | `printing.bufferCleared` | At a job: the memory of the printer had to be cleared after a broken transfer before this job was confirmed. It is unclear whether it was printed. |
| SET-3570 | 503 | `printing.queueHeld` | At a job for a pool: the queue of the chosen printer is on hold, so another member takes the job. |
| SET-3590 | 503 | `printing.computerOffline` | At a job: the computer the printer is connected to does not report. Nothing was sent, the job waits. |
| SET-3591 | 503 | `printing.computerNoAnswer` | At a job: the computer did not take the job in time. Nothing was sent, the job waits. |
| SET-3592 | 503 | `printing.computerLost` | At a job: the computer disappeared after the job was handed over. The job is `unclear`. |
| SET-3593 | 503 | `printing.targetNotAllowed` | At a job: the administrator of the computer has not cleared this printer or address. |
| SET-3594 | 503 | `printing.agentTooOld` | At a job: the agent does not know this kind of connection or printer language. |
| SET-3595 | 503 | `printing.dataTransfer` | At a job: the agent could not get the print data intact. Nothing was sent. |
| SET-3596 | 503 | `printing.dataStalled` | At a job: the line to the computer is too slow or keeps breaking: `args.computer`, `args.percent` of the print data arrived. Nothing was sent. The job waits; after three attempts without progress it is held. |
| SET-4002 | 409 | `history.noPreview` | The label cannot be drawn again: the template or the printed values are gone. |
| SET-4020 | 409 | `history.archive.folderUnusable` | The server cannot write to the archive folder (`args.folder`). Nothing was removed from the history. |
| SET-4021 | 409 | `history.archive.fileMissing` | The archive file is not on the server that wrote it (`args.node`). |
| SET-4022 | 409 | `history.archive.fileDamaged` | The archive file does not match its checksum and is not read. |
| SET-4023 | 409 | `history.archive.busy` | The archive is being written, brought back or removed, or its entries are in the history at the moment. |
| SET-4030 | 409 | `reports.userReportOff` | Reports by person are switched off in the settings. |
| SET-5000 | 409 | `webapps.notPublished` | The web app is not published or has been withdrawn. |
| SET-5001 | 403 | `webapps.networkDenied` | The web app may not be used from this network. |
| SET-5002 | 409 | `webapps.recordsGone` | Chosen records no longer exist (`args.keys`). |
| SET-5003 | 409 | `webapps.notOffered` | The web app does not offer this, for example records or reprinting. |
| SET-5010 | 409 | `webapps.confirmMany` | Many people would get access at once (`args.count`). Repeat with `confirmed`. |
| SET-5011 | 403 | `webapps.cannotShare` | Nobody can pass on templates or printers they may not use themselves (`args.names`). |
| SET-5012 | 403 | `webapps.cannotWidenData` | Operators would see more data than before. That needs the permission in `args.permission`. |
| SET-5020 | 401 | `webapps.stationUnknown` | This device is not a station, or it has been disconnected. |
| SET-5021 | 404 | `webapps.pairingInvalid` | The pairing code is wrong or has expired. |
| SET-5022 | 401 | `webapps.codeWrong` | Unknown short code or badge. |
| SET-5023 | 409 | `webapps.badgeTaken` | The badge already belongs to somebody. |
| SET-5024 | 403 | `webapps.methodOff` | This way of signing in is switched off at the station. |
| SET-5025 | 429 | `webapps.codesLocked` | Short codes and badges are locked at this station after too many wrong ones, until `args.until` (`args.retryAfter` seconds). `args.password`: signing in with name and password works. |
| SET-5030 | 410 | `webapps.linkInvalid` | The one-time link has been used or has expired. |
| SET-5031 | 422 | `webapps.fileInvalid` | The file is not a list of members. |
| SET-6000 | 404 | `variables.unknown` | There is no global variable with this id or name. |
| SET-6001 | 422 | `variables.valueInvalid` | The value breaks the rules of the variable; `fields` says which. |
| SET-6002 | 409 | `variables.counterExhausted` | The counter has given out its last number and does not start over. |
| SET-6003 | 409 | `variables.counterTooShort` | The counter has fewer numbers left than the job needs. Nothing was reserved. |
| SET-6004 | 409 | `variables.valueChanged` | The value is no longer the one named in `expected`; `args.value` is the present one. |
| SET-6006 | 422 | `variables.fileInvalid` | The file is not a readable file of global variables. |
| SET-6020 | 404 | `variables.connectionUnknown` | The data connection does not exist or is switched off. |
| SET-6021 | 409 | `variables.connectionNoTarget` | The data connection has neither a target for the environment of this server nor a default one. |
| SET-6022 | 422 | `variables.connectionFailed` | The database or data file cannot be used. `args.reason` is the kind of failure, `args.detail` the message of the driver without secrets. |
| SET-6023 | 422 | `variables.sourceNotAllowed` | The template names a database that is not a data connection of this server. |
| SET-6024 | 422 | `variables.queryNotAllowed` | The template brings its own SQL query, which the data connection does not allow. |
| SET-6025 | 409 | `variables.dataFileMissing` | The data file is no longer in the library. |
| SET-6026 | 409 | `variables.targetMoved` | Replacements now lead the connection to another server or account than the one its password was entered for. Enter the password again. |
| SET-6027 | 422 | `variables.writesNotAllowed` | The data connection does not allow automations to write (`args.name`). |
| SET-6028 | 422 | `variables.columnMissing` | The table (`args.table`) does not have the column (`args.column`). |
| SET-6029 | 422 | `variables.columnValue` | The value does not fit the column (`args.column`, `args.value`). |
| SET-6030 | 404 | `variables.replacementsUnknown` | The replacement table does not exist or is switched off. |
| SET-6031 | 409 | `variables.replacementsSecret` | Replacements for data connections cannot be tried, because that would reveal them. |
| SET-6100 | 422 | `automation.incomplete` | The draft is incomplete or contradictory; `fields` says where. |
| SET-6101 | 409 | `automation.sourceInUse` | Another running automation uses the same folder, port, table or mailbox (`args.name`). |
| SET-6102 | 409 | `automation.notRunning` | The automation is stopped or was never activated. |
| SET-6103 | 401 | `automation.keyInvalid` | Wrong key for an HTTP input, or the address of the sender is not allowed. |
| SET-6104 | 409 | `automation.accountUnavailable` | The account the automation prints with is locked or was deleted. |
| SET-6105 | 422 | `automation.inputUnreadable` | The input does not have the structure that is set; `args.detail` says why. |
| SET-6106 | 422 | `automation.fieldMissing` | A field is missing in the input. |
| SET-6107 | 422 | `automation.nothingMatches` | No print fits a record. |
| SET-6108 | 422 | `automation.numberInvalid` | The number of labels or copies is not a usable number. |
| SET-6109 | 422 | `automation.formulaFailed` | A formula cannot be calculated. |
| SET-6110 | 422 | `automation.tooManyRecords` | More records or print jobs than allowed (`args.max`). |
| SET-6111 | 422 | `automation.folderUnavailable` | The folder cannot be reached or written to. |
| SET-6112 | 422 | `automation.folderNotAllowed` | The folder is not inside one that an administrator has approved. |
| SET-6113 | 422 | `automation.portUnavailable` | The TCP port is taken or outside the approved range. |
| SET-6115 | 409 | `automation.unclear` | It can no longer be found out whether the input was printed. It is not repeated automatically. |
| SET-6116 | 409 | `automation.inputGone` | The stored input was deleted after the retention time. |
| SET-6117 | 409 | `automation.wrongState` | Not possible in this state, for example cancelling a finished run. |
| SET-6118 | 422 | `automation.notPrinted` | In messages with the key `automation.notPrintedBecause`: `args.missing` of the `args.jobs` print jobs of a run were not printed. `args.reason` is the reason of the first one, `args.job` its ID. |
| SET-6119 | 422 | `automation.tooSlow` | Reading or calculating took too long. |
| SET-6120 | 422 | `automation.templateMissing` | The data name no template. |
| SET-6121 | 503 | `automation.queueFull` | 10,000 inputs of this automation are waiting already. |
| SET-6122 | 413 | `automation.inputTooLarge` | The input is larger than the setting allows. |
| SET-6123 | 422 | `automation.mailboxFailed` | The mailbox cannot be read or changed; `args.detail` is a text of Setzerei with the reason (`automation.mailbox.*`). What the mail server answered is in the server log. |
| SET-6124 | 500 | `automation.unexpected` | Unexpected error; details are in the server log. |
| SET-6125 | 422 | `automation.inputIncomplete` | The connection ended in the middle of a transmission. |
| SET-6126 | 422 | `automation.keyNotNumber` | New rows can be recognised by a rising number only if the key column is numeric (`args.column`). |
| SET-6127 | 422 | `automation.rowNotFound` | No row has this value (`args.value`) in the key column (`args.column`); nothing was changed. |
| SET-6128 | 422 | `automation.keyNotUnique` | Several rows have this value in the key column; nothing was changed. |
| SET-6129 | 422 | `automation.filesSkipped` | `args.count` files of the folder cannot be read or moved, for example `args.name`; `args.detail` says why. The others are processed. |
| SET-6130 | 503 | `automation.connectionsFull` | The TCP input refused a connection from `args.address`, because `args.max` are open. |
| SET-6131 | 422 | `automation.inputCrashed` | The server broke down `args.count` times while working on this input; it is not tried again by itself. |
| SET-6132 | 422 | `automation.mailServerNotAllowed` | The mail server (`args.server`) is not one an administrator has entered. |
| SET-6133 | 422 | `automation.numberAmbiguous` | A number such as `1.000` can mean two things. Set the notation in the format of the data, see [automation.md](automation.md#numbers). |
| SET-6134 | 422 | `automation.tooManyValues` | The input has more fields (`args.fields`) or values (`args.values`) than allowed. |
| SET-6135 | 409 | `automation.filesNotReturned` | Waiting files (`args.count`, in `args.path`) cannot be put back into the watched folder, so the automation was not deleted. `leaveFiles=true` deletes it anyway. |
| SET-6136 | 422 | `automation.printerUnknown` | The printer (`args.name`) does not exist, or the account of the automation must not print there. |
| SET-6137 | 422 | `automation.templateUnknown` | The template (`args.name`) does not exist, or the account of the automation must not print it. Not approved, withdrawn and retired templates have their own codes (SET-2502, SET-2503, SET-2003). |
| SET-6138 | 422 | `automation.valuesInvalidBecause` | In messages of the history: values of a run do not match the template. `args.reasons` lists the fields without the values; the run itself has SET-1003 with `fields`. |
| SET-7010 | 409 | `operations.noticeNotDismissible` | This notice reports a lasting problem and disappears only when the problem is solved. |
| SET-7011 | 409 | `operations.taskRunning` | The task is already running. |
| SET-7012 | 409 | `operations.backupUnsupported` | Setzerei backs up SQLite only; use the tools of PostgreSQL. |
| SET-7020 | 500 | `operations.secretUnreadable` | A stored secret was encrypted with another master key. |
| SET-7021 | 429 | `operations.tooManyStreams` | Too many open event streams for one session. |
| SET-7022 | 422 | `operations.workCrashed` | The server broke down `args.count` times while doing this, for example while checking or drawing the same content. It is not tried again until another version of the server runs, see [installation.md](installation.md#if-the-server-breaks-down). |
| SET-7100 | 409 | `mail.notConfigured` | No mail server is set up. |
| SET-7101 | 502 | `mail.hostUnknown` | The name of the mail server cannot be resolved. |
| SET-7102 | 502 | `mail.connectFailed` | The mail server does not answer. |
| SET-7103 | 502 | `mail.tlsFailed` | The encrypted connection failed: invalid certificate, or the port does not offer this kind of encryption. |
| SET-7104 | 502 | `mail.signInFailed` | The mail server rejected the user name or the password. |
| SET-7105 | 502 | `mail.senderRefused` | The mail server does not accept the sender address. |
| SET-7106 | 502 | `mail.recipientRefused` | The mail server does not accept the recipient. |
| SET-7107 | 502 | `mail.refused` | The mail server rejected the message. |
| SET-7108 | 409 | `mail.noAddress` | No email address is known for a recipient. |
| SET-7109 | 409 | `mail.nothingToRetry` | The mail was delivered or never had an address and cannot be sent again. |
| SET-7120 | 502 | `alerts.webhookUnreachable` | A webhook target does not answer. |
| SET-7121 | 502 | `alerts.webhookRefused` | A webhook target answered with something other than 2xx (`args.status`). Redirects count as refused. |
| SET-7122 | 409 | `alerts.webhookOff` | The webhook target was deleted or switched off before the call was sent. |
| SET-7500 | 401 | `exchange.keyInvalid` | The key of another server is unknown, revoked, expired or not allowed from this network. |
| SET-7501 | 404 | `exchange.notOffered` | The key does not cover this content. |
| SET-7510 | 502 | `exchange.unreachable` | The source of a sync does not answer (`args.url`, `args.detail`). |
| SET-7511 | 502 | `exchange.certificate` | The certificate of the source is not trusted. `args.reason` says why, `args.fingerprint`, `args.subject` and `args.until` describe it. |
| SET-7512 | 502 | `exchange.keyRejected` | The source refuses the key. |
| SET-7513 | 502 | `exchange.notSetzerei` | Something else than Setzerei answers at the address. |
| SET-7514 | 502 | `exchange.tooNew` | The source uses a newer form of the sync. Update the target first. |
| SET-7515 | 409 | `exchange.sameServer` | The source is this server itself or a copy with the same identity. |
| SET-7516 | 409 | `exchange.otherServer` | Another server than before answers at the address; nothing is fetched. |
| SET-7517 | 502 | `exchange.damaged` | The checksum of a fetched file does not match. |
| SET-7518 | 502 | `exchange.sourceFailed` | The source answered with an error (`args.status`, `args.code`). |
| SET-7519 | 502 | `exchange.answerTooLarge` | The answer of the source is larger than allowed. |
| SET-7520 | 409 | `exchange.runActive` | This source is being compared or applied already. |
| SET-7521 | 409 | `exchange.runState` | The run is in a state that does not allow this (`args.state`). |
| SET-7522 | 409 | `exchange.sourceOff` | The source is disabled. |
| SET-7523 | 409 | `exchange.changedMeanwhile` | The object was changed after the preview and was left out. |
| SET-7524 | 409 | `exchange.unmapped` | Printers or other references of the object have no counterpart here. |
| SET-7525 | 409 | `exchange.objectExists` | An object with this name exists and does not belong to the source. |
| SET-7526 | 409 | `exchange.withdrawn` | The source no longer offers `args.name`: its approval was withdrawn after the preview, or it was deleted. Nothing is fetched. |
| SET-7527 | 409 | `exchange.superseded` | The source offers another state of `args.name` than in the preview. Compare again. |
| SET-7530 | 409 | `exchange.protected` | The file or folder is managed by another server (`args.source`) and cannot be changed here. |
| SET-7540 | 422 | `exchange.archiveInvalid` | The archive cannot be read, or its index is not valid. `args.detail` names the place. |
| SET-7541 | 422 | `exchange.tooMuch` | The import exceeds the limits of the settings. |
| SET-7542 | 422 | `exchange.folderNotAllowed` | The folder on the server is not approved for imports or cannot be read. |
| SET-7543 | 409 | `exchange.importState` | The import is in a state that does not allow this (`args.state`). |
| SET-7544 | 422 | `exchange.fileUnreadable` | A file of the import cannot be read. |
| SET-8001 | 507 | `clients.driveFull` | A program put more helper files on the network drive than one person may have there. They disappear by themselves after a day. |
| SET-8002 | 423 | `clients.locked` | Another program or person has the file open on the network drive, or the request does not name the lock. |
| SET-8003 | 403 | `clients.notOnDrive` | The network drive does not offer this, for example locking a folder or replacing one. Use the web interface. |
| SET-8004 | 403 | `clients.insecure` | The network drive answers only over HTTPS or on the server itself. |
| SET-8005 | 507 | `clients.tooManyProperties` | A program wants to store more than `args.count` WebDAV properties with one file or folder, or one longer than `args.max` characters. |
| SET-8006 | 403 | `clients.noTrash` | A file manager tries to create or use a recycle bin of its own (`.Trash-1000`, `$RECYCLE.BIN`) on the network drive. Delete directly; the library has a recycle bin. |
| SET-8007 | 409 | `clients.folderGone` | A program saves a file it has open, but its folder was renamed, moved or deleted in the meantime. Only in the list of refused saves; the answer itself is a 409 without a code. |
| SET-8010 | 409 | `clients.tooManyWatches` | Nobody can watch more than `args.max` files and folders. Watch the folder above them. |

SET-7100 to SET-7109 and SET-7120 to SET-7122 also appear as the reason of a failed delivery in the lists of mails and alerts. `args.detail` holds the answer of the other side.

## Codes of the browser

The interface reports these itself. They never appear in answers of the API.

| Code | Key | Meaning |
|---|---|---|
| SET-1900 | `ui.err.unexpected` | An error of the interface without a more precise reason. |
| SET-1901 | `ui.err.pageScript` | The page could not be displayed because of an error in the interface. |
| SET-1902 | `ui.err.offline` | The server cannot be reached. |
| SET-1903 | `ui.err.badResponse` | The answer does not come from Setzerei or is incomplete, for example an error page of a proxy. `args.status` is the HTTP status. |
| SET-1904 | `ui.err.timeout` | The server did not answer in time. |
| SET-1905 | `ui.err.notFound` | The server answered with 404 without an error of its own, for example because a proxy leads somewhere else. |
| SET-1906 | `ui.err.language` | The texts of a language could not be loaded. |
| SET-1907 | `ui.err.clipboard` | The browser did not allow access to the clipboard. |
| SET-1908 | `ui.form.errRequired` | A required entry is missing in a dialog. |
| SET-1909 | `ui.err.fileType` | The chosen file has a type that is not accepted here. |
| SET-1910 | `ui.err.fileSize` | The chosen file is too large. |
| SET-1911 | `ui.err.signedOut` | The server or a proxy answered with 401 without an error of its own. |
