// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Inhalt einer Datei zum Herunterladen.</summary>
public sealed record FileContent(string Id, string Name, string Revision, string ContentSha256, byte[] Bytes);

/// <summary>Vorgang an einer Datei für den Detailbereich.</summary>
/// <param name="At">Zeitpunkt.</param>
/// <param name="Action">Vorgang wie im Systemverlauf.</param>
/// <param name="By">Wer.</param>
/// <param name="Details">Weitere Angaben.</param>
public sealed record FileEvent(DateTimeOffset At, string Action, PrincipalRef By, System.Text.Json.Nodes.JsonNode? Details);

/// <summary>Gespeichert von einem Programm, das keine Fassungen kennt und keinen Kommentar mitschicken kann (Netzlaufwerk).</summary>
/// <param name="Device">Name des Geräts; steht als Quelle an der Fassung.</param>
/// <param name="Merge">So lange nach dem ersten Speichern ersetzen weitere derselben Person vom selben Gerät diese Fassung, statt neue anzulegen.</param>
internal sealed record ProgramSave(string Device, TimeSpan Merge)
{
    /// <summary>Läuft als Erstes in derselben Transaktion: was mit dem Speichern gelten oder geschehen muss, sonst geschieht beides nicht.</summary>
    public Func<DbTx, Task>? With { get; init; }

    public static Task RunAsync(DbTx tx, ProgramSave? save) => save?.With?.Invoke(tx) ?? Task.CompletedTask;
}

/// <summary>Dateien hochladen, auschecken, einchecken, zurücksetzen, umbenennen und ansehen.</summary>
internal sealed class FileService(
    Db db, LibraryTrees trees, FileReader reader, FolderService folders, ContentIntake intake, RevisionWriter writer, IContentStore contents, ISettings settings, IAuditLog audit, IEventHub events, Clock clock, IEnumerable<IRevisionUse> uses, IApprovalGate? gate = null, ILibraryProtection? protection = null)
{
    private const int MaxComment = 2000;

    /// <summary>Meldungen an die Oberfläche.</summary>
    public IEventHub Events => events;

    public Task<Page<FileItem>> ListAsync(IAccess access, ListQuery query, FileScope scope, CancellationToken ct = default) => db.ReadAsync(r => reader.ListAsync(r, access, query, scope), ct);

    /// <summary>Werte, die in einem Feld vorkommen: <c>tag</c>, <c>step</c>, <c>printer</c>, <c>font</c>, <c>barcodeType</c> oder <c>variable</c>.</summary>
    public Task<IReadOnlyList<LibraryFacet>> FacetAsync(IAccess access, ListQuery query, FileScope scope, string field, CancellationToken ct = default) => db.ReadAsync(r => reader.FacetAsync(r, access, query, scope, field), ct);

    public Task<FileDetail> GetAsync(IAccess access, string id, CancellationToken ct = default) => db.ReadAsync(r => DetailAsync(r, access, id), ct);

    public Task<FileDetail> FindAsync(IAccess access, string path, CancellationToken ct = default) => db.ReadAsync(async r => await DetailAsync(r, access, (await reader.FindAsync(r, access, path)).Id), ct);

    /// <summary>Revisionen, neueste zuerst; ohne Recht an Entwürfen nur, was freigegeben ist.</summary>
    public Task<IReadOnlyList<RevisionItem>> RevisionsAsync(IAccess access, string id, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var file = await FileReader.LoadAsync(r, access, id);
        access.RequireFolder(file.FolderId, FolderRight.Read);
        return await ItemsAsync(r, file, await VisibleRevisionsAsync(r, access, file));
    }, ct);

    /// <summary>Eine Revision: Nummer, <c>latest</c>, <c>published</c> oder Kennung.</summary>
    public Task<RevisionItem> RevisionAsync(IAccess access, string id, string revision, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var file = await FileReader.LoadAsync(r, access, id);
        access.RequireFolder(file.FolderId, FolderRight.Read);
        return (await ItemsAsync(r, file, [await reader.RevisionAsync(r, access, file, revision)]))[0];
    }, ct);

    private async Task<IReadOnlyList<RevisionItem>> ItemsAsync(DbSession session, FileRow file, IReadOnlyList<RevisionRow> rows)
    {
        var states = gate is null ? null : await gate.StatesAsync(session, [.. rows.Select(v => v.Id)]);
        return [.. rows.Select(v => new RevisionItem
        {
            Id = v.Id, Number = v.Number, Latest = v.Id == file.LatestId, Published = v.Id == file.PublishedId, PublishedAt = v.PublishedAt, PublishedBy = PrincipalRef.FromColumn(v.PublishedBy), Size = v.Size,
            ContentSha256 = v.ContentSha256, Comment = v.Comment, Origin = EnumText.Parse<RevisionOrigin>(v.Origin), Source = v.Source, Saves = v.Saves, State = states?.GetValueOrDefault(v.Id), Issue = FileReader.WorstOf(v.Issues),
            CreatedAt = v.CreatedAt, CreatedBy = PrincipalRef.FromColumn(v.CreatedBy),
        })];
    }

    /// <summary>Letzte Vorgänge an der Datei.</summary>
    public Task<IReadOnlyList<FileEvent>> HistoryAsync(IAccess access, string id, int limit, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var file = await FileReader.LoadAsync(r, access, id);
        access.RequireFolder(file.FolderId, FolderRight.Read);
        var entries = await AuditService.OfTargetAsync(r, "file", id, limit);
        // Ohne Recht an Entwürfen bleibt verborgen, dass und wie daran gearbeitet wird.
        if (!access.HasFolder(file.FolderId, FolderRight.ReadDrafts)) entries = [.. entries.Where(e => e.Action is "file.published" or "file.withdrawn" or "file.moved" or "file.retired" or "file.activated")];
        return (IReadOnlyList<FileEvent>)[.. entries.Select(e => new FileEvent(e.At, e.Action, new PrincipalRef(e.Actor.Id, e.Actor.Name, e.Actor.Kind), SetzereiJson.ReadObject(SetzereiJson.Write(e.Details))))];
    }, ct);

    /// <summary>Name des eigenen Zwischenstands anstelle einer Revision.</summary>
    internal const string Working = "working";

    internal static bool IsWorking(string? revision) => string.Equals(revision, Working, StringComparison.OrdinalIgnoreCase);

    /// <summary>Prüfsumme des eigenen Zwischenstands; scheitert, wenn jemand anderes die Datei hat oder noch nichts gespeichert ist.</summary>
    internal static async Task<string> WorkingContentAsync(DbSession session, IAccess access, FileRow file) =>
        (await OwnCheckoutAsync(session, access, file)).ContentSha256 ?? throw LibraryErrors.RevisionNotFound.With(("name", file.Name), ("revision", Working));

    /// <summary>Inhalt einer Revision; <c>working</c> ist der eigene Zwischenstand beim Auschecken.</summary>
    public async Task<FileContent> ContentAsync(IAccess access, string id, string? revision, CancellationToken ct = default)
    {
        var (file, sha, number) = await db.ReadAsync(async r =>
        {
            var found = await FileReader.LoadAsync(r, access, id);
            access.RequireFolder(found.FolderId, FolderRight.Read);
            if (IsWorking(revision)) return (found, await WorkingContentAsync(r, access, found), Working);
            var row = await reader.RevisionAsync(r, access, found, revision);
            return (found, row.ContentSha256, row.Number);
        }, ct);
        return new FileContent(file.Id, file.Name, number, sha, await contents.GetAsync(sha, ct) ?? throw CommonErrors.NotFound.Error());
    }

    /// <summary>Legt eine Datei an oder, je nach <see cref="UploadInput.Conflict"/>, eine neue Revision.</summary>
    public async Task<UploadResult> UploadAsync(IAccess access, UploadInput input, CancellationToken ct = default)
    {
        var validation = new Validation();
        var name = LibraryNames.Check(validation, "name", input.Name);
        var path = LibraryNames.Split(input.Path);
        foreach (var part in path) LibraryNames.Check(validation, "path", part);
        var comment = validation.Text("comment", input.Comment, MaxComment, multiline: true);
        validation.ThrowIfInvalid();

        // Prüfen und Packen geschieht vor der Transaktion; Verweise der Vorlage gelten ab dem Zielordner, auch wenn ihn erst das Hochladen anlegt.
        var near = await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            var target = tree.Find(input.FolderId)?.Id;
            if (input.FolderId is not null && target is null) throw CommonErrors.NotFound.Error();
            foreach (var part in path) target = tree.Child(target, part)?.Id ?? target;
            access.RequireFolder(target, FolderRight.Write);
            return target;
        }, ct);
        var content = await intake.PrepareAsync(name, input.Content, input.FolderId, ct, path);
        var uncommented = input.From is null && string.IsNullOrEmpty(comment) && (await settings.GetAsync<LibrarySettings>(ct)).CommentRequired; // zählt nur für weitere Revisionen

        var (result, id, folderId) = await db.WriteAsync(async tx =>
        {
            await ProgramSave.RunAsync(tx, input.From);
            var (target, _) = await folders.EnsureAsync(tx, access, input.FolderId, path);
            var existing = input.Conflict == UploadConflict.Rename ? null
                : await tx.ScalarAsync<string>("SELECT id FROM library_files WHERE place = @place AND name_key = @key", new { place = LibraryNames.Place(target), key = NameKey.Of(name) });
            if (existing is not null && input.Conflict == UploadConflict.Error) throw CommonErrors.NameTaken.ForField("name");
            if (existing is not null)
            {
                if (uncommented) throw CommonErrors.Invalid.ForField("comment", "library.commentRequired");
                var file = await LockAsync(tx, existing);
                var added = await ReviseAsync(tx, access, file, content, input.From is null ? RevisionOrigin.Uploaded : RevisionOrigin.Saved, comment, input.From?.Device, from: input.From);
                return (added is null ? "unchanged" : "revised", file.Id, target);
            }
            var free = input.Conflict == UploadConflict.Rename ? await LibraryNames.FreeAsync(name, true, n => LibraryNames.IsTakenAsync(tx, target, n)) : name;
            if (await LibraryNames.IsTakenAsync(tx, target, free)) throw CommonErrors.NameTaken.ForField("name");
            var (created, revision) = await writer.CreateAsync(tx, access, target, free, content, input.From is null ? RevisionOrigin.Uploaded : RevisionOrigin.Saved, comment, input.From?.Device);
            await RecordAsync(tx, access, "file.created", created, "created", new { revision = revision.Number, comment, path = await PathAsync(tx, created) });
            return ("created", created.Id, target);
        }, ct);
        return new UploadResult(result, await ReloadAsync(access, id, folderId, near, ct));
    }

    /// <summary>Neuer Inhalt ohne Auschecken: gleich als Revision.</summary>
    public async Task<UploadResult> SaveAsync(IAccess access, string id, byte[] bytes, string? comment, int? version, CancellationToken ct = default, ProgramSave? from = null)
    {
        var text = await CommentAsync(comment, ct, required: from is null);
        var file = await RequireWritableAsync(access, id, ct);
        var content = await intake.PrepareAsync(file.Name, bytes, file.FolderId, ct);
        var changed = await db.WriteAsync(async tx =>
        {
            await ProgramSave.RunAsync(tx, from);
            var current = await LockAsync(tx, id, version);
            return await ReviseAsync(tx, access, current, content, from is null ? RevisionOrigin.Uploaded : RevisionOrigin.Saved, text, from?.Device, from: from) is not null;
        }, ct);
        return new UploadResult(changed ? "revised" : "unchanged", await GetAsync(access, id, ct));
    }

    /// <summary>Sperrt eine Datei für andere. Was man selbst schon ausgecheckt hat, bleibt es.</summary>
    public async Task<FileDetail> CheckOutAsync(IAccess access, string id, CancellationToken ct = default)
    {
        await RequireWritableAsync(access, id, ct);
        return await db.WriteAsync(async tx =>
        {
            var file = await LockAsync(tx, id);
            access.RequireFolder(file.FolderId, FolderRight.Write);
            if (await CheckoutAsync(tx, id) is { } held) return held.OwnerId == FileReader.OwnerId(access.Actor) ? await DetailAsync(tx, access, id) : throw Held(file, held);
            await protection.RequireFileAsync(tx, access, file);
            var latest = await LatestAsync(tx, file);
            if (gate is not null) await gate.RequireEditableAsync(tx, access, RevisionWriter.RefOf(file, latest));
            await tx.ExecuteAsync("INSERT INTO library_checkouts (file_id, owner_id, owner, since) VALUES (@Id, @ownerId, @owner, @now)",
                new { file.Id, ownerId = FileReader.OwnerId(access.Actor), owner = access.Actor.ToRef().ToColumn(), now = clock.UnixMs });
            await TouchAsync(tx, file);
            await RecordAsync(tx, access, "file.checkedOut", file, "checkedOut", new { revision = latest.Number });
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    /// <summary>Speichert einen Zwischenstand. Andere sehen weiter die letzte eingecheckte Revision.</summary>
    public async Task<FileDetail> SaveWorkingCopyAsync(IAccess access, string id, byte[] bytes, CancellationToken ct = default, ProgramSave? from = null)
    {
        var file = await RequireWritableAsync(access, id, ct);
        await db.ReadAsync(r => OwnCheckoutAsync(r, access, file), ct);
        var content = await intake.PrepareAsync(file.Name, bytes, file.FolderId, ct);
        return await db.WriteAsync(async tx =>
        {
            await ProgramSave.RunAsync(tx, from);
            var current = await LockAsync(tx, id);
            await OwnCheckoutAsync(tx, access, current);
            await RevisionWriter.RequireCommandsAsync(tx, access, content, (await LatestAsync(tx, current)).ContentSha256);
            await intake.PutAsync(tx, content);
            await tx.ExecuteOneAsync("UPDATE library_checkouts SET content_sha256 = @Sha256, size = @Size, template_hash = @TemplateHash, issues = @Issues, saved_at = @now WHERE file_id = @id",
                new { id, content.Sha256, content.Size, content.TemplateHash, content.Issues, now = clock.UnixMs });
            await TouchAsync(tx, current);
            LibraryEvents.File(events, clock, tx, current, "saved", access.Actor);
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    /// <summary>
    /// Beendet das Auschecken und legt aus <paramref name="bytes"/> oder dem Zwischenstand eine Revision an. Gibt es beides nicht oder ist der
    /// Inhalt gleich geblieben, endet nur die Sperre.
    /// </summary>
    public async Task<UploadResult> CheckInAsync(IAccess access, string id, byte[]? bytes, string? comment, CancellationToken ct = default, ProgramSave? from = null)
    {
        var text = await CommentAsync(comment, ct, required: from is null);
        var file = await RequireWritableAsync(access, id, ct);
        var checkout = await db.ReadAsync(r => OwnCheckoutAsync(r, access, file), ct);
        if (bytes is null && checkout.ContentSha256 is { } saved) bytes = await contents.GetAsync(saved, ct);
        var content = bytes is null ? null : await intake.PrepareAsync(file.Name, bytes, file.FolderId, ct);
        var changed = await db.WriteAsync(async tx =>
        {
            var current = await LockAsync(tx, id);
            var held = await OwnCheckoutAsync(tx, access, current);
            if (held.SavedAt != checkout.SavedAt) throw CommonErrors.Changed.With(("version", current.Version)); // inzwischen kam ein neuerer Zwischenstand
            await tx.ExecuteOneAsync("DELETE FROM library_checkouts WHERE file_id = @id", new { id });
            var revision = content is null ? null : await ReviseAsync(tx, access, current, content, from is null ? RevisionOrigin.CheckedIn : RevisionOrigin.Saved, text, from?.Device, from: from);
            if (revision is null)
            {
                await TouchAsync(tx, current);
                await RecordAsync(tx, access, "file.checkedIn", current, "checkedIn", new { unchanged = true });
            }
            return revision is not null;
        }, ct);
        return new UploadResult(changed ? "revised" : "unchanged", await GetAsync(access, id, ct));
    }

    /// <summary>Beendet das eigene Auschecken; ein Zwischenstand geht verloren.</summary>
    public Task<FileDetail> DiscardAsync(IAccess access, string id, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var file = await LockAsync(tx, id);
        RequireVisible(access, file);
        var checkout = await OwnCheckoutAsync(tx, access, file);
        await UnlockAsync(tx, access, file, "file.checkoutDiscarded", new { lostChanges = checkout.SavedAt is not null });
        return await DetailAsync(tx, access, id);
    }, ct);

    /// <summary>Löst eine fremde Sperre; braucht das Recht zum Verwalten des Ordners.</summary>
    public Task<FileDetail> ReleaseAsync(IAccess access, string id, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var file = await LockAsync(tx, id);
        RequireVisible(access, file);
        access.RequireFolder(file.FolderId, FolderRight.Manage);
        var checkout = await CheckoutAsync(tx, id) ?? throw LibraryErrors.NotCheckedOut.With(("name", file.Name));
        await UnlockAsync(tx, access, file, "file.lockReleased", new { owner = PrincipalRef.FromColumn(checkout.Owner)?.Name, lostChanges = checkout.SavedAt is not null });
        return await DetailAsync(tx, access, id);
    }, ct);

    /// <summary>Kopiert eine ältere Revision als neue aktuelle; der Verlauf bleibt vollständig.</summary>
    public async Task<FileDetail> RollbackAsync(IAccess access, string id, string revision, string? comment, CancellationToken ct = default)
    {
        var text = await CommentAsync(comment, ct, required: false);
        var (file, source) = await db.ReadAsync(async r =>
        {
            var found = await FileReader.LoadAsync(r, access, id);
            access.RequireFolder(found.FolderId, FolderRight.Write);
            return (found, await reader.RevisionAsync(r, access, found, revision));
        }, ct);
        // Noch einmal prüfen: Was früher angenommen wurde, kann heute gegen Grenzen oder Regeln verstoßen.
        var content = await intake.PrepareAsync(file.Name, await contents.GetAsync(source.ContentSha256, ct) ?? throw CommonErrors.NotFound.Error(), file.FolderId, ct);
        await db.WriteAsync(async tx =>
        {
            var current = await LockAsync(tx, id);
            if (await CheckoutAsync(tx, id) is { } held) throw Held(current, held);
            await ReviseAsync(tx, access, current, content, RevisionOrigin.RolledBack, text, source.Number);
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Ändert Name, Bemerkung, Schlagwörter oder den Zustand „stillgelegt“.</summary>
    public Task<FileDetail> UpdateAsync(IAccess access, string id, FileInput input, int? version, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        await UpdateAsync(tx, access, id, input, version);
        return await DetailAsync(tx, access, id);
    }, ct);

    /// <summary>Dasselbe in der Transaktion des Aufrufers.</summary>
    public async Task UpdateAsync(DbTx tx, IAccess access, string id, FileInput input, int? version = null)
    {
        var file = await LockAsync(tx, id, version);
        RequireVisible(access, file);
        var validation = new Validation();
        var name = input.Name.HasValue ? LibraryNames.Check(validation, "name", input.Name.Value) : file.Name;
        var description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : file.Description;
        validation.ThrowIfInvalid();
        if (input.Name.HasValue || input.Description.HasValue || input.Tags.HasValue)
        {
            access.RequireFolder(file.FolderId, FolderRight.Write);
            await protection.RequireFileAsync(tx, access, file);
        }
        if (name != file.Name)
        {
            await RequireUnlockedAsync(tx, access, file);
            // Die Art hängt an der Endung und mit ihr die Prüfung beim Ablegen; deshalb bleibt sie.
            RequireSameExtension(file, name);
            if (await LibraryNames.IsTakenAsync(tx, file.FolderId, name, file.Id)) throw CommonErrors.NameTaken.ForField("name");
        }
        var reason = validation.Text("comment", input.Comment, MaxComment, multiline: true);
        validation.ThrowIfInvalid();
        var changes = new AuditChanges().Add("name", file.Name, name).Add("description", file.Description, description);
        if (input.Tags.HasValue) await TagStore.SetAsync(tx, "file", id, input.Tags.Value, changes);
        var action = "file.updated";
        var retired = input.Retired.Or(file.Retired);
        if (retired != file.Retired)
        {
            access.RequireFolder(file.FolderId, FolderRight.Manage);
            // Auch mitten in einer Freigabe: Was nicht mehr gedruckt werden soll, wartet nicht auf deren Ende.
            if (await CheckoutAsync(tx, file.Id) is { } held && held.OwnerId != FileReader.OwnerId(access.Actor)) throw Held(file, held);
            changes.Add("retired", file.Retired, retired);
            if (changes.Items.Count == 1) action = retired ? "file.retired" : "file.activated";
        }
        if (changes.Any)
        {
            await tx.ExecuteOneAsync("UPDATE library_files SET name = @name, name_key = @key, description = @description, retired = @retired, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
                new { id, name, key = NameKey.Of(name), description, retired = retired ? 1 : 0, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            file.Name = name;
            await RecordAsync(tx, access, action, file, "updated", string.IsNullOrEmpty(reason) ? null : new { comment = reason }, changes);
        }
    }

    /// <summary>Führt eine Aktion an vielen Dateien aus; ein Fehler betrifft nur seine Datei.</summary>
    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, string? comment, CancellationToken ct = default) => action switch
    {
        "checkOut" => BulkResult.RunAsync(ids, id => CheckOutAsync(access, id, ct)),
        "checkIn" => BulkResult.RunAsync(ids, id => CheckInAsync(access, id, null, comment, ct)),
        "discard" => BulkResult.RunAsync(ids, id => DiscardAsync(access, id, ct)),
        "release" => BulkResult.RunAsync(ids, id => ReleaseAsync(access, id, ct)),
        "retire" or "activate" => BulkResult.RunAsync(ids, id => UpdateAsync(access, id, new FileInput { Retired = action == "retire", Comment = comment }, null, ct)),
        _ => throw BulkInput.UnknownAction(),
    };

    /// <summary>Verwendete Schlagwörter sichtbarer Dateien und Ordner, häufigste zuerst.</summary>
    public Task<IReadOnlyList<TagUsage>> TagsAsync(IAccess access, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var (where, args) = FileReader.Visible(access);
        var (see, seeIds) = access.Folders(FolderRight.See).Sql("o.id", "seen");
        args.Add("seen", seeIds);
        return await r.QueryAsync<TagRow>(
            $"""
            SELECT MIN(t.name) AS name, COUNT(*) AS count FROM library_tags t
            WHERE (t.target_kind = 'file' AND t.target_id IN (SELECT f.id FROM library_files f WHERE {where})) OR (t.target_kind = 'folder' AND t.target_id IN (SELECT o.id FROM library_folders o WHERE o.trash_id IS NULL AND {see}))
            GROUP BY t.name_key ORDER BY COUNT(*) DESC, t.name_key LIMIT 500
            """, args) is var rows ? (IReadOnlyList<TagUsage>)[.. rows.Select(t => new TagUsage(t.Name, t.Count))] : [];
    }, ct);

    // ---- gemeinsam mit den anderen Diensten der Ablage ----

    /// <summary>Sperrt die Zeile bis zum Ende der Transaktion und liest sie dann.</summary>
    public static async Task<FileRow> LockAsync(DbTx tx, string id, int? version = null)
    {
        await tx.ExecuteAsync("UPDATE library_files SET version = version WHERE id = @id", new { id });
        var file = await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @id AND trash_id IS NULL", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || file.Version == version ? file : throw CommonErrors.Changed.With(("version", file.Version));
    }

    public static async Task<RevisionRow> LatestAsync(DbSession session, FileRow file) => (await session.FirstAsync<RevisionRow>("SELECT * FROM library_revisions WHERE id = @LatestId", new { file.LatestId }))!;

    public static Task<CheckoutRow?> CheckoutAsync(DbSession session, string id) => session.FirstAsync<CheckoutRow>("SELECT * FROM library_checkouts WHERE file_id = @id", new { id });

    public static ApiException Held(FileRow file, CheckoutRow held) => LibraryErrors.CheckedOut.With(("name", file.Name), ("owner", PrincipalRef.FromColumn(held.Owner)?.Name), ("since", held.Since));

    /// <summary>Kein Abgleich schützt die Datei, niemand anderes hat sie ausgecheckt, und der Schritt der Freigabe erlaubt Änderungen.</summary>
    public async Task RequireUnlockedAsync(DbSession session, IAccess access, FileRow file)
    {
        await protection.RequireFileAsync(session, access, file);
        if (await CheckoutAsync(session, file.Id) is { } held && held.OwnerId != FileReader.OwnerId(access.Actor)) throw Held(file, held);
        if (gate is not null) await gate.RequireEditableAsync(session, access, RevisionWriter.RefOf(file, await LatestAsync(session, file)));
    }

    public static void RequireSameExtension(FileRow file, string name)
    {
        if (!Path.GetExtension(name).Equals(Path.GetExtension(file.Name), StringComparison.OrdinalIgnoreCase)) throw CommonErrors.Invalid.ForField("name", "library.extensionFixed", ("extension", Path.GetExtension(file.Name)));
    }

    public static void RequireVisible(IAccess access, FileRow file)
    {
        if (!FileReader.IsVisible(access, file)) throw CommonErrors.NotFound.Error();
    }

    public async Task RecordAsync(DbTx tx, IAccess access, string action, FileRow file, string change, object? details, AuditChanges? changes = null)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("library", action) { Target = new AuditTarget("file", file.Id, file.Name), Changes = changes?.Items ?? [], Details = details });
        LibraryEvents.File(events, clock, tx, file, change, access.Actor);
    }

    public async Task<string> PathAsync(DbSession session, FileRow file) => (await trees.GetAsync(session)).PathOf(file.FolderId, file.Name);

    /// <summary>Hängt eine Revision an; <c>null</c>, wenn der Inhalt schon der neueste ist.</summary>
    public async Task<RevisionRow?> ReviseAsync(DbTx tx, IAccess access, FileRow file, IntakeContent content, RevisionOrigin origin, string? comment, string? source = null, RevisionNumber? number = null, ProgramSave? from = null)
    {
        access.RequireFolder(file.FolderId, FolderRight.Write);
        await RequireUnlockedAsync(tx, access, file);
        var latest = await LatestAsync(tx, file);
        if (latest.ContentSha256 == content.Sha256 && !await StartsAnewAsync()) return null;
        var merge = from is not null && await MayMergeAsync(tx, access, file, latest, from);
        var revision = await writer.AddAsync(tx, access, file, latest, content, origin, comment, source, number, merge);
        var action = origin switch { RevisionOrigin.CheckedIn => "file.checkedIn", RevisionOrigin.RolledBack => "file.rolledBack", _ => "file.revised" };
        await RecordAsync(tx, access, action, file, "revised", new { revision = revision.Number, comment, source, merged = merge ? true : (bool?)null });
        return revision;

        // Eine Freigabe hält auch Bilder und Daten fest. Wer die jetzigen drucken will, lässt dieselbe Vorlage noch einmal freigeben.
        async Task<bool> StartsAnewAsync() => origin == RevisionOrigin.RolledBack && latest.Id == file.PublishedId && gate is not null && await gate.WorkflowOfAsync(tx, file.FolderId) is not null;
    }

    // ---- innen ----

    /// <summary>
    /// Wer in einem Programm alle paar Minuten speichert, soll keine Flut von Fassungen erzeugen. Ersetzt wird nur die eigene letzte vom selben
    /// Gerät, kurz nach ihrem ersten Speichern, solange niemand sie benutzt: kein Druck, kein Schritt in der Freigabe.
    /// </summary>
    private async Task<bool> MayMergeAsync(DbTx tx, IAccess access, FileRow file, RevisionRow latest, ProgramSave from)
    {
        if (from.Merge <= TimeSpan.Zero || latest.Origin != EnumText.Of(RevisionOrigin.Saved) || latest.Source != from.Device || PrincipalRef.FromColumn(latest.CreatedBy)?.Id != access.Actor.Id
            || (latest.MergedSince ?? latest.CreatedAt) + from.Merge <= clock.Now) return false;
        // Eine freigegebene Fassung bleibt, auch wenn der Ablauf erst nach ihr eingeführt wurde.
        if (gate is not null && await gate.WorkflowOfAsync(tx, file.FolderId) is not null && (latest.PublishedAt is not null || !await gate.IsUntouchedAsync(tx, latest.Id))) return false;
        foreach (var use in uses)
        {
            if ((await use.InUseAsync(tx, [latest.Id])).Count > 0) return false;
        }
        return true;
    }

    private async Task UnlockAsync(DbTx tx, IAccess access, FileRow file, string action, object details)
    {
        await tx.ExecuteOneAsync("DELETE FROM library_checkouts WHERE file_id = @Id", new { file.Id });
        await TouchAsync(tx, file);
        await RecordAsync(tx, access, action, file, "unlocked", details);
    }

    private static Task TouchAsync(DbTx tx, FileRow file) => tx.ExecuteOneAsync("UPDATE library_files SET version = version + 1 WHERE id = @Id", new { file.Id });

    private static async Task<CheckoutRow> OwnCheckoutAsync(DbSession session, IAccess access, FileRow file)
    {
        var checkout = await CheckoutAsync(session, file.Id) ?? throw LibraryErrors.NotCheckedOut.With(("name", file.Name));
        return checkout.OwnerId == FileReader.OwnerId(access.Actor) ? checkout : throw Held(file, checkout);
    }

    private Task<FileView> RequireWritableAsync(IAccess access, string id, CancellationToken ct) => db.ReadAsync(async r =>
    {
        var file = await FileReader.LoadAsync(r, access, id);
        access.RequireFolder(file.FolderId, FolderRight.Write);
        return file;
    }, ct);

    private async Task<string?> CommentAsync(string? comment, CancellationToken ct, bool required = true)
    {
        var validation = new Validation();
        var text = validation.Text("comment", comment, MaxComment, multiline: true);
        if (string.IsNullOrEmpty(text) && required && (await settings.GetAsync<LibrarySettings>(ct)).CommentRequired) validation.Add("comment", "library.commentRequired");
        validation.ThrowIfInvalid();
        return text;
    }

    /// <summary>Datei nach dem Hochladen: In einem eben angelegten Ordner kennen die geladenen Rechte ihn noch nicht, dort gelten die des Ordners darüber.</summary>
    private Task<FileDetail> ReloadAsync(IAccess access, string id, string? folderId, string? near, CancellationToken ct) => db.ReadAsync(r => DetailAsync(r, access, id, folderId == near ? null : near ?? ""), ct);

    private async Task<IReadOnlyList<RevisionRow>> VisibleRevisionsAsync(DbSession session, IAccess access, FileRow file)
    {
        var rows = await session.QueryAsync<RevisionRow>("SELECT * FROM library_revisions WHERE file_id = @Id ORDER BY position DESC", new { file.Id });
        if (access.HasFolder(file.FolderId, FolderRight.ReadDrafts)) return rows;
        var workflow = gate is not null && await gate.WorkflowOfAsync(session, file.FolderId) is not null;
        return [.. rows.Where(v => v.Id == file.PublishedId || (!workflow && v.PublishedAt is not null))];
    }

    private async Task<FileDetail> DetailAsync(DbSession session, IAccess access, string id, string? rightsFolder = null)
    {
        if (rightsFolder is not null) access = new InheritedAccess(access, rightsFolder.Length == 0 ? null : rightsFolder);
        var file = await FileReader.LoadAsync(session, access, id);
        var tree = await trees.GetAsync(session);
        var item = (await reader.MapAsync(session, access, tree, [file]))[0];
        var revisions = await VisibleRevisionsAsync(session, access, file);
        var shown = revisions.FirstOrDefault(v => v.Id == item.RevisionId);
        return new FileDetail
        {
            Id = item.Id, FolderId = item.FolderId, Name = item.Name, Path = item.Path, Kind = item.Kind, Description = item.Description, Tags = item.Tags, RevisionId = item.RevisionId, Revision = item.Revision,
            PublishedRevision = item.PublishedRevision, Size = item.Size, ContentSha256 = item.ContentSha256, Width = item.Width, Height = item.Height, Retired = item.Retired, CheckedOut = item.CheckedOut, State = item.State,
            Issue = item.Issue, CreatedAt = item.CreatedAt, CreatedBy = item.CreatedBy, UpdatedAt = item.UpdatedAt, UpdatedBy = item.UpdatedBy, Version = item.Version,
            Comment = shown?.Comment, Issues = FileReader.IssuesOf(shown?.Issues), Rights = FolderService.RightsAt(access, file.FolderId), RevisionCount = revisions.Count, Actions = await ActionsAsync(session, access, file),
            ProtectedBy = protection is null ? null : (await protection.FileAsync(session, file.Id, file.FolderId))?.SourceName, Foreign = revisions.Any(v => v.Origin is "synced" or "imported"),
        };
    }

    /// <summary>Vorabprüfung aller Vorgänge, damit Oberfläche und Programme den Grund zeigen können, bevor jemand es versucht.</summary>
    private async Task<IReadOnlyDictionary<string, ErrorInfo?>> ActionsAsync(DbSession session, IAccess access, FileRow file)
    {
        var checkout = await CheckoutAsync(session, file.Id);
        var mine = checkout?.OwnerId == FileReader.OwnerId(access.Actor);
        var held = checkout is null ? null : Held(file, checkout).ToInfo();
        var foreign = mine ? null : held;
        var guarded = (await protection.OfAsync(session, access, file))?.ToInfo();
        var write = Right(FolderRight.Write) ?? guarded;
        var manage = Right(FolderRight.Manage);
        var locked = foreign;
        if (locked is null && gate is not null && write is null)
        {
            try
            {
                await gate.RequireEditableAsync(session, access, RevisionWriter.RefOf(file, await LatestAsync(session, file)));
            }
            catch (ApiException ex)
            {
                locked = ex.ToInfo();
            }
        }
        var delete = Right(FolderRight.Delete) ?? guarded;
        if (delete is null && file.PublishedId is not null && !access.Has(Permissions.LibraryDeletePublished) && gate is not null && await gate.WorkflowOfAsync(session, file.FolderId) is not null) delete = LibraryErrors.DeletePublished.With(("name", file.Name)).ToInfo();
        var notMine = mine ? null : held ?? LibraryErrors.NotCheckedOut.With(("name", file.Name)).ToInfo();
        return new Dictionary<string, ErrorInfo?>
        {
            ["read"] = Right(FolderRight.Read),
            ["print"] = Right(FolderRight.Print) ?? (file.Retired ? LibraryErrors.Retired.With(("name", file.Name)).ToInfo() : file.FileKind != LibraryFileKind.Template ? LibraryErrors.NotATemplate.With(("name", file.Name)).ToInfo()
                : file.PublishedId is null ? (await reader.NotPublishedAsync(session, file)).ToInfo() : null),
            ["save"] = write ?? locked,
            ["checkOut"] = write ?? (mine ? null : locked),
            ["checkIn"] = write ?? notMine,
            ["discard"] = notMine,
            ["release"] = manage ?? (checkout is null ? notMine : null),
            ["rollback"] = write ?? held ?? locked,
            ["edit"] = write,
            ["rename"] = write ?? locked,
            ["move"] = delete ?? write ?? locked,
            ["delete"] = delete ?? locked,
            ["retire"] = manage ?? foreign,
        };

        ErrorInfo? Right(FolderRight right) => access.HasFolder(file.FolderId, right) ? null : new ErrorInfo(CommonErrors.Forbidden.Code, CommonErrors.Forbidden.Key, new Dictionary<string, object?> { ["permission"] = $"folder.{EnumText.Of(right)}" });
    }

    private sealed class TagRow
    {
        public string Name { get; set; } = "";
        public int Count { get; set; }
    }
}

/// <summary>
/// Rechte in einem Ordner, den die geladenen Rechte noch nicht kennen, weil dieselbe Anfrage ihn angelegt hat: Er erbt von
/// <paramref name="knownFolderId"/>.
/// </summary>
internal sealed class InheritedAccess(IAccess inner, string? knownFolderId) : IAccess
{
    public Actor Actor => inner.Actor;
    public bool IsAdministrator => inner.IsAdministrator;
    public IReadOnlyList<string> RoleIds => inner.RoleIds;
    public IReadOnlyList<string> GroupIds => inner.GroupIds;
    public bool Has(string permission) => inner.Has(permission);
    public bool HasFolder(string? folderId, FolderRight right) => inner.HasFolder(knownFolderId, right);
    public bool HasPrinterGroup(string? groupId, PrinterRight right) => inner.HasPrinterGroup(groupId, right);
    public void Require(string permission) => inner.Require(permission);
    public void RequireFolder(string? folderId, FolderRight right) => inner.RequireFolder(knownFolderId, right);
    public void RequirePrinterGroup(string? groupId, PrinterRight right) => inner.RequirePrinterGroup(groupId, right);
    public RightScope Folders(FolderRight right) => inner.Folders(right);
    public IReadOnlyList<RoleScope> FoldersByRole(FolderRight right) => inner.FoldersByRole(right);
    public RightScope PrinterGroups(PrinterRight right) => inner.PrinterGroups(right);
    public bool IsPassage(string folderId) => inner.IsPassage(folderId);
}

/// <summary>Schlagwörter an Dateien und Ordnern.</summary>
internal static class TagStore
{
    private const int MaxTags = 30;

    /// <summary>Ersetzt alle Schlagwörter; gleiche Wörter in anderer Schreibweise zählen einmal.</summary>
    public static async Task SetAsync(DbTx tx, string kind, string id, IReadOnlyList<string>? tags, AuditChanges changes)
    {
        var validation = new Validation();
        var wanted = (tags ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select((t, i) => validation.Required($"tags.{i}", t, 50)).DistinctBy(NameKey.Of).ToList();
        if (wanted.Count > MaxTags) validation.Add("tags", "common.tooMany", ("max", MaxTags));
        validation.ThrowIfInvalid();
        var current = await tx.QueryAsync<string>("SELECT name FROM library_tags WHERE target_kind = @kind AND target_id = @id ORDER BY name_key", new { kind, id });
        wanted = [.. wanted.OrderBy(NameKey.Of, StringComparer.Ordinal)];
        if (current.SequenceEqual(wanted)) return;
        await tx.ExecuteAsync("DELETE FROM library_tags WHERE target_kind = @kind AND target_id = @id", new { kind, id });
        foreach (var name in wanted) await tx.ExecuteAsync("INSERT INTO library_tags (target_kind, target_id, name, name_key) VALUES (@kind, @id, @name, @key)", new { kind, id, name, key = NameKey.Of(name) });
        changes.Add("tags", current, (IReadOnlyList<string>)wanted);
    }

    public static async Task CopyAsync(DbTx tx, string kind, string from, string to) =>
        await tx.ExecuteAsync("INSERT INTO library_tags (target_kind, target_id, name, name_key) SELECT target_kind, @to, name, name_key FROM library_tags WHERE target_kind = @kind AND target_id = @from", new { kind, from, to });
}
