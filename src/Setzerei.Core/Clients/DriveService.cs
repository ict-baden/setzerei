// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Clients;

/// <summary>
/// Die Ablage als Netzlaufwerk. Programme kennen weder Fassungen noch Auschecken: Sie schreiben Hilfsdateien, löschen, benennen um und legen neu
/// an. Hier wird daraus, was gemeint ist – eine neue Fassung derselben Datei. Rechte, Prüfung der Vorlagen und Freigabe gelten wie überall,
/// denn alles geht durch die Dienste der Ablage.
/// </summary>
internal sealed class DriveService(
    Db db, LibraryTrees trees, FileService files, FolderService folders, TransferService transfers, TrashService trash, ContentIntake intake, DriveScratch scratch, DriveLocks locks, DriveRefusals refusals, IContentStore contents, ISettings settings, Clock clock,
    ILibraryProtection? protection = null)
{
    /// <summary>So lange nach dem Löschen setzt eine gleichnamige Datei derselben Person den Verlauf der alten fort.</summary>
    private static readonly TimeSpan Revives = TimeSpan.FromMinutes(15);

    private const int MaxProperties = 20, MaxPropertyLength = 4000;

    /// <summary>Sprache für Gründe, die Plakette fertig formuliert: die der Person, sonst die Vorgabe des Servers.</summary>
    public async Task<string> LanguageAsync(DriveUser user, CancellationToken ct) => user.Language ?? (await settings.GetAsync<GeneralSettings>(ct)).DefaultLanguage;

    public Task<DriveSettings> SettingsAsync(CancellationToken ct) => settings.GetAsync<DriveSettings>(ct);

    /// <summary>Größte Datei, die angenommen wird.</summary>
    public async Task<long> MaxBytesAsync(CancellationToken ct) => intake.MaxBytes(await settings.GetAsync<LibrarySettings>(ct));

    // ---- Lesen ----

    /// <summary>Ein Eintrag, bei Ordnern auf Wunsch mit dem, was direkt darin liegt.</summary>
    public Task<IReadOnlyList<DriveEntry>> ListAsync(DriveUser user, IReadOnlyList<string> path, bool children, CancellationToken ct) => db.ReadAsync(async r =>
    {
        var tree = await trees.GetAsync(r);
        var spot = await ResolveAsync(r, tree, user, path);
        var self = ItemOf(user, spot) ?? throw CommonErrors.NotFound.Error();
        var items = new List<DriveItem> { self };
        if (children && self.Folder) items.AddRange(await ChildrenAsync(r, tree, user, self));
        var place = !self.Folder ? spot.Place : PlaceOf(self);
        var held = await locks.InAsync(r, user.UserId, spot.Place, items.Where(i => !i.Folder && i.InLibrary).Select(i => i.Id));
        var within = children && place != spot.Place ? await locks.InAsync(r, user.UserId, place, []) : [];
        var byFile = held.Where(k => k.FileId is not null).ToLookup(k => k.FileId!, StringComparer.Ordinal);
        var byName = held.Concat(within).Where(k => k.FileId is null).ToLookup(k => (k.Place, k.NameKey));
        var properties = (await r.QueryAsync<PropertyRow>("SELECT target_id, namespace, name, value FROM clients_properties WHERE target_id {IN ids} ORDER BY namespace, name", new { ids = JsonList.Of(items.Select(i => i.Id).Where(i => i.Length > 0)) })).ToLookup(p => p.TargetId, StringComparer.Ordinal);
        return (IReadOnlyList<DriveEntry>)[.. items.Select(i =>
        {
            var held = i.Folder ? null : i.InLibrary ? byFile[i.Id].FirstOrDefault() : byName[(i == self ? spot.Place : place, NameKey.Of(i.Name))].FirstOrDefault();
            return new DriveEntry(i, held is null ? null : locks.Show(held, user.UserId), [.. properties[i.Id].Select(p => new DriveProperty(p.Namespace, p.Name, p.Value))]);
        })];
    }, ct);

    /// <summary>Eintrag und bei Dateien der Inhalt.</summary>
    public async Task<(DriveItem Item, byte[] Bytes)> ReadAsync(DriveUser user, IReadOnlyList<string> path, bool content, CancellationToken ct)
    {
        var spot = await db.ReadAsync(async r => await ResolveAsync(r, await trees.GetAsync(r), user, path), ct);
        return await ReadAsync(user, spot, content, ct);
    }

    /// <summary>
    /// Der Inhalt, wie er beim Nachsehen an dieser Stelle war. Wer ihn weitergibt, muss ihn hier holen und nicht noch einmal über den Pfad:
    /// Dazwischen kann ein neuer Entwurf entstanden sein, und <see cref="OriginAsync"/> beschriebe dann eine andere Fassung.
    /// </summary>
    private async Task<(DriveItem Item, byte[] Bytes)> ReadAsync(DriveUser user, Spot spot, bool content, CancellationToken ct)
    {
        var item = ItemOf(user, spot) ?? throw CommonErrors.NotFound.Error();
        if (item.Folder) return (item, []);
        if (spot.File is { } file) user.Access.RequireFolder(file.FolderId, FolderRight.Read);
        return (item, content && item.ContentSha256 is { } sha ? await contents.GetAsync(sha, ct) ?? throw CommonErrors.NotFound.Error() : []);
    }

    // ---- Schreiben ----

    /// <summary>Speichert einen Inhalt; <c>true</c>, wenn es an der Stelle vorher nichts gab.</summary>
    public Task<(bool Created, DriveItem Item)> SaveAsync(DriveUser user, IReadOnlyList<string> path, byte[] bytes, DriveConditions conditions, CancellationToken ct) => TryAsync(user, path, "save", async () =>
    {
        Spot spot;
        try
        {
            spot = await ForWriteAsync(user, path, conditions, ct);
        }
        catch (DriveNoParentException) when (path.Count > 0 && conditions.Tokens.Any())
        {
            // Der Ordner einer geöffneten Datei ist weg. Das Programm meldet höchstens, dass es nicht ging; was zu tun ist, steht auf der Seite.
            if (await locks.IsOwnAsync(user.UserId, conditions.Tokens, ct)) await refusals.AddAsync(user.UserId, user.Device, string.Join('/', path), "save", ClientErrors.FolderGone.With(("name", path[^1])).ToInfo(), ct);
            throw;
        }
        if (spot.IsFolder) throw new DriveMethodException();
        var created = !spot.Exists;
        if (spot.File is null && (spot.InScratch || DriveNames.IsHelper(spot.Name))) await StoreAsync(user, spot, bytes, ct);
        else if (bytes.Length > 0) await SaveContentAsync(user, spot, bytes, conditions, ct);
        // Viele Programme legen eine Datei erst leer an und füllen sie dann. Eine vorhandene leeren sie dabei nur zum Schein.
        else if (spot.File is null && spot.Gone is null) await StoreAsync(user, spot, [], ct);
        return (created, await ItemAsync(user, path, ct));
    }, ct);

    public Task CreateFolderAsync(DriveUser user, IReadOnlyList<string> path, DriveConditions conditions, CancellationToken ct) => TryAsync(user, path, "folder", async () =>
    {
        var spot = await ForWriteAsync(user, path, conditions, ct);
        if (spot.Exists || spot.Hidden) throw new DriveMethodException();
        if (path.Any(DriveNames.IsTrash)) throw ClientErrors.NoTrash.Error();
        if (spot.InScratch || DriveNames.IsHelperFolder(spot.Name))
        {
            await db.WriteAsync(async tx => await scratch.PutAsync(tx, new ScratchRow { UserId = user.UserId, Place = spot.Place, Name = spot.Name, Kind = ScratchRow.FolderKind }, long.MaxValue), ct);
            return true;
        }
        await folders.CreateAsync(user.Access, new FolderInput { ParentId = spot.FolderId, Name = spot.Name }, ct);
        return true;
    }, ct);

    /// <summary>Löscht. Was in der Ablage liegt, kommt in den Papierkorb.</summary>
    public Task DeleteAsync(DriveUser user, IReadOnlyList<string> path, DriveConditions conditions, CancellationToken ct) => TryAsync(user, path, "delete", async () =>
    {
        var spot = await ForWriteAsync(user, path, conditions, ct);
        if (!spot.Exists) throw CommonErrors.NotFound.Error();
        if (path.Count == 0) throw ClientErrors.NotOnDrive.Error();
        if (spot.Folder is { } folder) await trash.DeleteFolderAsync(user.Access, folder.Id, null, ct);
        else if (spot.Scratch is { } row) await db.WriteAsync(tx => DriveScratch.RemoveAsync(tx, user.UserId, row.Id), ct);
        else await DeleteFileAsync(user, spot, conditions, ct);
        return true;
    }, ct);

    /// <summary>Verschiebt oder benennt um; <c>true</c>, wenn es am Ziel vorher nichts gab.</summary>
    public Task<bool> MoveAsync(DriveUser user, IReadOnlyList<string> from, IReadOnlyList<string> to, bool overwrite, DriveConditions conditions, CancellationToken ct) => TryAsync(user, to, "move", async () =>
    {
        var source = await ForWriteAsync(user, from, conditions, ct);
        if (!source.Exists) throw CommonErrors.NotFound.Error();
        if (from.Count == 0 || to.Count == 0) throw ClientErrors.NotOnDrive.Error();
        if ((source.IsFolder ? to : to.Take(to.Count - 1)).Any(DriveNames.IsTrash)) throw ClientErrors.NoTrash.Error();
        var target = await ForWriteAsync(user, to, DriveConditions.None, ct, conditions.Tokens);
        var same = source.SameAs(target);
        if (same && source.Name == target.Name) throw ClientErrors.NotOnDrive.Error();
        var created = !target.Exists;
        if (!same && !created && !overwrite) throw new DrivePreconditionException();
        if (source.Folder is not null) await MoveFolderAsync(user, source, target, same, [.. conditions.Tokens], ct);
        else if (source.Scratch is { } row) await MoveScratchAsync(user, source, row, target, same, ct);
        else await MoveFileAsync(user, source, target, same, ct);
        return created;
    }, ct);

    /// <summary>Kopiert; <c>true</c>, wenn es am Ziel vorher nichts gab.</summary>
    public Task<bool> CopyAsync(DriveUser user, IReadOnlyList<string> from, IReadOnlyList<string> to, bool overwrite, bool deep, DriveConditions conditions, CancellationToken ct) => TryAsync(user, to, "copy", async () =>
    {
        var source = await FindAsync(user, from, ct);
        if (!source.Exists) throw CommonErrors.NotFound.Error();
        await CheckAsync(user, source, conditions, ct);
        if (from.Count == 0 || to.Count == 0) throw ClientErrors.NotOnDrive.Error();
        var target = await ForWriteAsync(user, to, DriveConditions.None, ct, conditions.Tokens);
        if (source.SameAs(target)) throw ClientErrors.NotOnDrive.Error();
        if (target.Exists && !overwrite) throw new DrivePreconditionException();
        if (source.IsFolder)
        {
            if (target.Exists || target.InScratch || source.Folder is not { } folder) throw ClientErrors.NotOnDrive.Error();
            if (deep) await transfers.CopyFolderToAsync(user.Access, folder.Id, target.FolderId, target.Name, ct);
            else await folders.CreateAsync(user.Access, new FolderInput { ParentId = target.FolderId, Name = target.Name }, ct);
            return true;
        }
        if (target.IsFolder) throw ClientErrors.NotOnDrive.Error();
        var (_, bytes) = await ReadAsync(user, source, true, ct);
        var origin = await OriginAsync(user, source, ct);
        var helper = target.File is null && (target.InScratch || DriveNames.IsHelper(target.Name));
        // Eine Kopie von Nicht-Freigegebenem bleibt eine, auch über eine vorhandene Datei oder auf dem Umweg über eine Hilfsdatei.
        if (!helper || (!target.InScratch && target.Place != source.Place)) await db.ReadAsync(r => RequireCopyableAsync(r, user, origin, target), ct);
        if (helper) await StoreAsync(user, target, bytes, ct, origin);
        else if (bytes.Length == 0) await StoreAsync(user, target, bytes, ct);
        else if (target.File is null && target.Gone is null && source.File is { } file && !IsWorking(user, file)) await transfers.CopyFileToAsync(user.Access, file.Id, target.FolderId, target.Name, ct);
        else await SaveContentAsync(user, target, bytes, DriveConditions.None, ct, origin);
        return !target.Exists;
    }, ct);

    /// <summary>Merkt Eigenschaften, die ein Programm an einen Eintrag schreibt.</summary>
    public async Task SetPropertiesAsync(DriveUser user, IReadOnlyList<string> path, IReadOnlyList<DriveProperty> changes, DriveConditions conditions, CancellationToken ct)
    {
        var spot = await ForWriteAsync(user, path, conditions, ct);
        var item = ItemOf(user, spot) ?? throw CommonErrors.NotFound.Error();
        if (item.Id.Length == 0) throw ClientErrors.NotOnDrive.Error();
        if (spot.Folder is { } folder && !user.Access.HasFolder(folder.Id, FolderRight.Write)) throw CommonErrors.Forbidden.Error();
        if (changes.Count == 0) return;
        if (spot.Folder is { } guarded) await db.ReadAsync(async r => { await protection.RequireFolderAsync(r, user.Access, guarded.Id, guarded.Name); return true; }, ct);
        if (changes.Any(c => c.Value?.Length > MaxPropertyLength || c.Namespace.Length > 500 || c.Name.Length > 200)) throw TooMany();
        await db.WriteAsync(async tx =>
        {
            foreach (var change in changes)
            {
                await tx.ExecuteAsync("DELETE FROM clients_properties WHERE target_id = @Id AND namespace = @Namespace AND name = @Name", new { item.Id, change.Namespace, change.Name });
                if (change.Value is not null) await tx.ExecuteAsync("INSERT INTO clients_properties (target_id, namespace, name, value) VALUES (@Id, @Namespace, @Name, @Value)", new { item.Id, change.Namespace, change.Name, change.Value });
            }
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM clients_properties WHERE target_id = @Id", new { item.Id }) > MaxProperties) throw TooMany();
        }, ct);

        static ApiException TooMany() => ClientErrors.TooManyProperties.With(("count", MaxProperties), ("max", MaxPropertyLength));
    }

    // ---- Sperren ----

    /// <summary>Sperrt; <c>Created</c>, wenn es den Eintrag vorher nicht gab.</summary>
    public async Task<(bool Created, DriveLock Lock)> LockAsync(DriveUser user, IReadOnlyList<string> path, string? owner, int? seconds, DriveConditions conditions, CancellationToken ct)
    {
        var spot = await FindAsync(user, path, ct);
        if (!spot.Parent) throw new DriveNoParentException();
        await CheckAsync(user, spot, conditions, ct);
        if (spot.IsFolder) throw ClientErrors.NotOnDrive.Error();
        if (await LockOfAsync(user, spot, ct) is not null) throw ClientErrors.Locked.With(("name", spot.Name));
        RequireWrite(user, spot);
        await RequireOpenAsync(user, spot, ct);
        var created = !spot.Exists;
        if (created)
        {
            if (spot.Hidden) throw CommonErrors.NameTaken.ForField("name");
            if (spot.Gone is null) await StoreAsync(user, spot, [], ct);
        }
        var row = await locks.TakeAsync(user, spot.Place, spot.Name, spot.File?.Id ?? spot.Gone?.FileId, owner, seconds, ct);
        return (created, locks.Show(row, user.UserId));
    }

    /// <summary>Verlängert die Sperre, die die Anfrage nennt.</summary>
    public async Task<DriveLock> RefreshAsync(DriveUser user, IReadOnlyList<string> path, int? seconds, DriveConditions conditions, CancellationToken ct)
    {
        var spot = await FindAsync(user, path, ct);
        if (await LockOfAsync(user, spot, ct) is not { } held || held.UserId != user.UserId || !conditions.Tokens.Contains(held.Token)) throw new DrivePreconditionException();
        return locks.Show(await locks.RefreshAsync(held, seconds, ct), user.UserId);
    }

    /// <summary>Entsperrt; <c>false</c>, wenn die Sperre nicht zu diesem Eintrag gehört.</summary>
    public async Task<bool> UnlockAsync(DriveUser user, IReadOnlyList<string> path, string token, CancellationToken ct)
    {
        var spot = await FindAsync(user, path, ct);
        if (await LockOfAsync(user, spot, ct) is not { } held || held.UserId != user.UserId || held.Token != token) return false;
        await locks.EndAsync(user.Access, held, ct);
        return true;
    }

    // ---- innen: was geschieht ----

    /// <summary>
    /// Bringt einen Inhalt an seine Stelle: als neue Fassung der Datei, die dort ist oder eben noch dort war, sonst als neue Datei.
    /// </summary>
    /// <param name="user">Wer.</param>
    /// <param name="spot">Wohin.</param>
    /// <param name="bytes">Inhalt.</param>
    /// <param name="conditions">Bedingungen für diese Stelle.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="origin">Datei der Ablage, aus der der Inhalt stammt, wenn ihn nicht das Programm geschrieben hat.</param>
    /// <param name="also">Geschieht zusammen mit dem Speichern oder gar nicht.</param>
    private async Task SaveContentAsync(DriveUser user, Spot spot, byte[] bytes, DriveConditions conditions, CancellationToken ct, DriveOrigin? origin = null, Func<DbTx, Task>? also = null)
    {
        if (spot.Hidden) throw CommonErrors.NameTaken.ForField("name");
        if (origin is not null) await db.ReadAsync(r => RequireCopyableAsync(r, user, origin, spot), ct); // schon hier, bevor etwas ausgecheckt oder aus dem Papierkorb geholt ist
        var save = new ProgramSave(user.Device, TimeSpan.FromMinutes((await SettingsAsync(ct)).MergeMinutes))
        {
            With = origin is null && also is null ? null : async tx =>
            {
                await RequireCopyableAsync(tx, user, origin, spot);
                if (also is not null) await also(tx);
            },
        };
        var fileId = spot.File?.Id ?? spot.Gone?.FileId;
        if (fileId is null && spot.Scratch is null) fileId = await trash.ReviveAsync(user.Access, spot.FolderId, spot.Name, Revives, ct);
        if (fileId is not null)
        {
            var held = await db.ReadAsync(r => FileService.CheckoutAsync(r, fileId), ct);
            var mine = held is not null && held.OwnerId == user.UserId;
            if (!mine && (await settings.GetAsync<LibrarySettings>(ct)).CommentRequired)
            {
                await files.CheckOutAsync(user.Access, fileId, ct); // einchecken kann erst die Person, mit Kommentar
                mine = true;
            }
            if (mine) await files.SaveWorkingCopyAsync(user.Access, fileId, bytes, ct, save);
            else
            {
                try
                {
                    await files.SaveAsync(user.Access, fileId, bytes, null, conditions.OnContent ? spot.File?.Version : null, ct, save);
                }
                catch (ApiException ex) when (ex.Code == CommonErrors.Changed.Code)
                {
                    throw new DrivePreconditionException();
                }
            }
            if (spot.Gone is { } gone) await db.WriteAsync(tx => DriveScratch.RemoveAsync(tx, user.UserId, gone.Id), ct);
            return;
        }
        var result = await files.UploadAsync(user.Access, new UploadInput { FolderId = spot.FolderId, Name = spot.Name, Content = bytes, Conflict = UploadConflict.Error, From = save }, ct);
        var announced = await db.ReadAsync(r => locks.OfPlaceAsync(r, user.UserId, spot.Place, spot.Name), ct);
        if (announced is not null) await locks.AttachAsync(user, announced, result.File.Id, ct);
        if (spot.Scratch is { } blank)
        {
            await db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("UPDATE clients_properties SET target_id = @file WHERE target_id = @blank", new { file = result.File.Id, blank = blank.Id });
                await tx.ExecuteAsync("DELETE FROM clients_scratch WHERE id = @Id", new { blank.Id });
            }, ct);
        }
    }

    /// <summary>Legt etwas nur für diese Person und nur für eine Weile ab.</summary>
    private async Task StoreAsync(DriveUser user, Spot spot, byte[] bytes, CancellationToken ct, DriveOrigin? origin = null)
    {
        var max = await MaxBytesAsync(ct);
        if (bytes.Length > max) throw LibraryErrors.FileTooLarge.With(("name", spot.Name), ("max", max / (1024 * 1024)));
        var blank = bytes.Length == 0 && !spot.InScratch && !DriveNames.IsHelper(spot.Name);
        if (blank) await intake.RequireTypeAsync(spot.Name, ct); // gleich ablehnen, nicht erst beim Füllen
        var prepared = bytes.Length == 0 ? null : contents.Prepare(bytes);
        await db.WriteAsync(async tx =>
        {
            if (prepared is not null) await contents.PutAsync(tx, prepared);
            await scratch.PutAsync(tx, new ScratchRow
            {
                UserId = user.UserId, Place = spot.Place, Name = spot.Name, Kind = blank ? ScratchRow.Blank : ScratchRow.Helper, ContentSha256 = prepared?.Sha256, Size = bytes.Length,
                FileId = origin?.FileId, RevisionId = origin?.RevisionId, Draft = origin?.Draft == true,
            }, 4 * max);
        }, ct);
    }

    private async Task DeleteFileAsync(DriveUser user, Spot spot, DriveConditions conditions, CancellationToken ct)
    {
        var file = spot.File!;
        // Wer diese Datei nicht löschen darf, kann trotzdem mit einem Programm speichern, das dazu löscht und umbenennt: Seine Hilfsdatei liegt schon daneben.
        if (user.Access.HasFolder(file.FolderId, FolderRight.Write) && !await MayDeleteAsync(user, file, ct) && await IsSavingAsync(user, spot, ct))
        {
            await PutAsideAsync(user, spot, ct);
            return;
        }
        var held = await LockOfAsync(user, spot, ct);
        await trash.DeleteFileAsync(user.Access, file.Id, conditions.OnContent ? file.Version : null, ct);
        if (held is not null) await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM clients_locks WHERE token = @Token", new { held.Token }), ct);
    }

    /// <summary>Das Recht reicht, auch für Freigegebenes.</summary>
    private Task<bool> MayDeleteAsync(DriveUser user, FileRow file, CancellationToken ct) => db.ReadAsync(async r =>
    {
        if (!user.Access.HasFolder(file.FolderId, FolderRight.Delete)) return false;
        try
        {
            await transfers.RequireDeletableAsync(r, user.Access, file);
            return true;
        }
        catch (ApiException ex) when (ex.Code == LibraryErrors.DeletePublished.Code)
        {
            return false;
        }
    }, ct);

    /// <summary>
    /// Neben der Datei liegt eine eben geschriebene Hilfsdatei mit ihrem neuen Inhalt. Was zu einer anderen Datei gehört oder nur nebenbei
    /// entsteht, zählt nicht: Sonst täte ein echtes Löschen so, als hätte es geklappt.
    /// </summary>
    private Task<bool> IsSavingAsync(DriveUser user, Spot spot, CancellationToken ct) => db.ReadAsync(async r =>
    {
        var helpers = await r.QueryAsync<string>("SELECT name FROM clients_scratch WHERE user_id = @UserId AND place = @Place AND kind = @helper AND size > 0 AND updated_at > @after AND expires_at > @now",
            new { user.UserId, spot.Place, helper = ScratchRow.Helper, after = clock.Now - DriveScratch.GoneKept, now = clock.UnixMs });
        if (helpers.Any(h => DriveNames.BelongsTo(h, spot.File!.Name))) return true;
        var anonymous = helpers.Where(DriveNames.IsAnonymous).ToList();
        if (anonymous.Count == 0) return false;
        var others = await r.QueryAsync<string>("SELECT name FROM library_files WHERE place = @Place AND id <> @Id", new { spot.Place, spot.File!.Id });
        return anonymous.Any(h => !others.Any(o => DriveNames.BelongsTo(h, o)));
    }, ct);

    /// <summary>Lässt eine Datei für diese Person an ihrer Stelle verschwinden. In der Ablage ändert sich nichts.</summary>
    private async Task PutAsideAsync(DriveUser user, Spot spot, CancellationToken ct)
    {
        var file = spot.File!;
        user.Access.RequireFolder(file.FolderId, FolderRight.Write);
        await db.ReadAsync(async r => { await files.RequireUnlockedAsync(r, user.Access, file); return true; }, ct);
        await db.WriteAsync(async tx => await scratch.PutAsync(tx, new ScratchRow { UserId = user.UserId, Place = spot.Place, Name = file.Name, Kind = ScratchRow.Gone, FileId = file.Id }, long.MaxValue), ct);
    }

    private async Task MoveScratchAsync(DriveUser user, Spot source, ScratchRow row, Spot target, bool same, CancellationToken ct)
    {
        var helper = target.File is null && (target.InScratch || (row.Kind == ScratchRow.FolderKind ? DriveNames.IsHelperFolder(target.Name) : DriveNames.IsHelper(target.Name)));
        if (row.Kind == ScratchRow.FolderKind)
        {
            if (target.Exists && !same) throw ClientErrors.NotOnDrive.Error();
            if (!helper)
            {
                // Ein eben angelegter Ordner bekommt seinen richtigen Namen. Mit Inhalt geht das nicht: Der ist nur vorübergehend.
                if (await db.ReadAsync(async r => (await scratch.InAsync(r, user.UserId, row.Id)).Count > 0, ct)) throw ClientErrors.NotOnDrive.Error();
                await folders.CreateAsync(user.Access, new FolderInput { ParentId = target.FolderId, Name = target.Name }, ct);
                await db.WriteAsync(tx => DriveScratch.RemoveAsync(tx, user.UserId, row.Id), ct);
                return;
            }
        }
        if (target.IsFolder && !same) throw ClientErrors.NotOnDrive.Error();
        if (row.Kind != ScratchRow.FolderKind && !helper && row.Size > 0)
        {
            var bytes = await contents.GetAsync(row.ContentSha256!, ct) ?? throw CommonErrors.NotFound.Error();
            await SaveContentAsync(user, target, bytes, DriveConditions.None, ct, await OriginAsync(user, source, ct));
            await db.WriteAsync(tx => DriveScratch.RemoveAsync(tx, user.UserId, row.Id), ct);
            return;
        }
        if (target.Hidden) throw CommonErrors.NameTaken.ForField("name");
        // Leeres ersetzt nie einen Inhalt der Ablage.
        await db.WriteAsync(tx => target.File is null ? scratch.MoveAsync(tx, row, target.Place, target.Name) : DriveScratch.RemoveAsync(tx, user.UserId, row.Id), ct);
        if (source.Place != target.Place || !same) await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM clients_locks WHERE user_id = @UserId AND place = @Place AND name_key = @key AND file_id IS NULL", new { user.UserId, source.Place, key = NameKey.Of(source.Name) }), ct);
    }

    private async Task MoveFileAsync(DriveUser user, Spot source, Spot target, bool same, CancellationToken ct)
    {
        var file = source.File!;
        if (target.IsFolder && !same) throw ClientErrors.NotOnDrive.Error();
        if (target.File is null && (target.InScratch || (DriveNames.IsHelper(target.Name) && !same)))
        {
            // Sicherheitskopie vor dem Speichern: Die Datei bleibt, wo sie ist, und wartet auf ihren neuen Inhalt.
            user.Access.RequireFolder(file.FolderId, FolderRight.Write);
            var origin = await OriginAsync(user, source, ct);
            await db.ReadAsync(async r =>
            {
                await files.RequireUnlockedAsync(r, user.Access, file);
                if (!target.InScratch && target.Place != source.Place) await RequireCopyableAsync(r, user, origin, target);
                return true;
            }, ct);
            var (_, copy) = await ReadAsync(user, source, true, ct);
            await EndLockAsync(user, source, ct);
            await PutAsideAsync(user, source, ct);
            await StoreAsync(user, target, copy, ct, origin);
            return;
        }
        if (target.Hidden) throw CommonErrors.NameTaken.ForField("name");
        if (!same && (target.File is not null || target.Gone is not null))
        {
            // Beides oder keines: Bliebe die Quelle nach dem Ersetzen liegen, meldete das Programm einen Fehler, und das Ziel wäre trotzdem anders.
            await db.ReadAsync(async r => { await trash.RequireDeletableAsync(r, user.Access, file); return true; }, ct);
            var held = await LockOfAsync(user, source, ct);
            var (_, bytes) = await ReadAsync(user, source, true, ct);
            await SaveContentAsync(user, target, bytes, DriveConditions.None, ct, await OriginAsync(user, source, ct), tx => trash.DeleteFileAsync(tx, user.Access, file.Id, file.Version));
            if (held is not null) await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM clients_locks WHERE token = @Token", new { held.Token }), ct);
            return;
        }
        await EndLockAsync(user, source, ct);
        if (target.Scratch is { } blank && !same) await db.WriteAsync(tx => DriveScratch.RemoveAsync(tx, user.UserId, blank.Id), ct);
        if (source.Place == target.Place) await files.UpdateAsync(user.Access, file.Id, new FileInput { Name = target.Name }, null, ct);
        else await transfers.MoveFileToAsync(user.Access, file.Id, target.FolderId, target.Name, ct);
    }

    private async Task MoveFolderAsync(DriveUser user, Spot source, Spot target, bool same, IReadOnlyCollection<string> tokens, CancellationToken ct)
    {
        var folder = source.Folder!;
        if ((target.Exists && !same) || target.InScratch) throw ClientErrors.NotOnDrive.Error();
        if (target.Hidden) throw CommonErrors.NameTaken.ForField("name");
        if (source.Place == target.Place)
        {
            await folders.UpdateAsync(user.Access, folder.Id, new FolderInput { Name = target.Name }, null, ct, tx => RequireClosedAsync(tx, user, folder, tokens));
            return;
        }
        await db.ReadAsync(async r => { await RequireClosedAsync(r, user, folder, tokens); return true; }, ct);
        await transfers.MoveFolderToAsync(user.Access, folder.Id, target.FolderId, target.Name, ct);
    }

    /// <summary>
    /// In dem Ordner hat niemand eine Datei offen. Programme kennen nur Pfade: Heißt der Ordner plötzlich anders, geht verloren, was sie noch
    /// speichern wollen. Im Browser ist das Umbenennen erlaubt, denn dort hängt alles an der Kennung.
    /// </summary>
    private async Task RequireClosedAsync(DbSession session, DriveUser user, FolderNode folder, IReadOnlyCollection<string> tokens)
    {
        var inside = (await TransferService.FilesInAsync(session, [.. (await trees.GetAsync(session)).Down(folder.Id)])).ToDictionary(f => f.Id, StringComparer.Ordinal);
        if (inside.Count == 0) return;
        ApiException Closed(string fileId, Func<FileRow, ApiException> error) => FileReader.IsVisible(user.Access, inside[fileId]) ? error(inside[fileId]) : ClientErrors.Locked.With(("name", folder.Name));
        var checkouts = await session.QueryAsync<CheckoutRow>("SELECT * FROM library_checkouts WHERE file_id {IN ids} AND owner_id <> @UserId ORDER BY since, file_id", new { ids = JsonList.Of(inside.Keys), user.UserId });
        if (checkouts.Count > 0) throw Closed(checkouts[0].FileId, f => FileService.Held(f, checkouts[0]));
        if ((await locks.InAsync(session, user.UserId, folder.Id, inside.Keys)).FirstOrDefault(k => k.FileId is not null && !tokens.Contains(k.Token)) is { } held) throw Closed(held.FileId!, f => ClientErrors.Locked.With(("name", f.Name)));
    }

    private async Task EndLockAsync(DriveUser user, Spot spot, CancellationToken ct)
    {
        if (await LockOfAsync(user, spot, ct) is { } held && held.UserId == user.UserId) await locks.EndAsync(user.Access, held, ct);
    }

    /// <summary>Woher der Inhalt an dieser Stelle stammt; <c>null</c>, wenn ihn ein Programm selbst geschrieben hat.</summary>
    private async Task<DriveOrigin?> OriginAsync(DriveUser user, Spot spot, CancellationToken ct)
    {
        if (spot.Scratch is { Kind: ScratchRow.Helper, FileId: { } copied } row) return new DriveOrigin(copied, row.RevisionId, row.Draft);
        if (spot.File is not { } file) return null;
        var revision = IsWorking(user, file) ? null : SeesLatest(user, file) ? file.LatestId : file.PublishedId;
        return new DriveOrigin(file.Id, revision, await db.ReadAsync(r => transfers.IsDraftAsync(r, file, revision), ct));
    }

    /// <summary>Der Inhalt darf an diese Stelle, ohne dass er damit an der Freigabe vorbeikäme. Zurück in seine eigene Datei darf er immer.</summary>
    private async Task<bool> RequireCopyableAsync(DbSession session, DriveUser user, DriveOrigin? origin, Spot target)
    {
        if (origin is not null && origin.FileId != (target.File?.Id ?? target.Gone?.FileId)) await transfers.RequireCopyableAsync(session, user.Access, origin.FileId, origin.RevisionId, origin.Draft, target.FolderId, target.Name);
        return true;
    }

    /// <summary>Die Person arbeitet an der Datei; sie sieht ihren Zwischenstand statt der letzten Fassung.</summary>
    private static bool IsWorking(DriveUser user, FileView file) => file.LockId == user.UserId && file.LockContent is not null;

    /// <summary>Sie sieht die neueste Fassung, nicht nur die freigegebene.</summary>
    private static bool SeesLatest(DriveUser user, FileView file) => user.Access.HasFolder(file.FolderId, FolderRight.ReadDrafts) || file.PublishedContent is null;

    // ---- innen: wo etwas liegt ----

    /// <summary>Eine Stelle auf dem Laufwerk und was dort für die Person liegt.</summary>
    private sealed record Spot
    {
        public required IReadOnlyList<string> Path { get; init; }

        /// <summary>Der Ordner, in dem die Stelle liegt, ist da.</summary>
        public bool Parent { get; init; }

        /// <summary>Kennung dieses Ordners, auch eines Hilfsordners; leer für die Wurzel.</summary>
        public string Place { get; init; } = "";

        /// <summary>Er ist ein Hilfsordner.</summary>
        public bool InScratch { get; init; }

        public FolderNode? Folder { get; init; }

        public FileView? File { get; init; }

        public ScratchRow? Scratch { get; init; }

        /// <summary>Die Datei der Ablage an dieser Stelle hat ein Programm beiseitegelegt.</summary>
        public ScratchRow? Gone { get; init; }

        /// <summary>Hier liegt etwas, das die Person nicht sehen darf.</summary>
        public bool Hidden { get; init; }

        public string Name => Path.Count == 0 ? "" : Path[^1];

        public string? FolderId => Place.Length == 0 ? null : Place;

        public bool IsFolder => Path.Count == 0 || Folder is not null || Scratch is { Kind: ScratchRow.FolderKind };

        public bool Exists => Path.Count == 0 || Folder is not null || File is not null || Scratch is not null;

        public bool SameAs(Spot other) => Place == other.Place && Parent && other.Parent && NameKey.Of(Name) == NameKey.Of(other.Name);
    }

    private async Task<Spot> ResolveAsync(DbSession session, LibraryTree tree, DriveUser user, IReadOnlyList<string> path)
    {
        if (path.Count == 0) return new Spot { Path = path, Parent = true };
        var (place, inScratch) = ("", false);
        foreach (var part in path.Take(path.Count - 1))
        {
            if (!inScratch && tree.Child(place.Length == 0 ? null : place, part) is { } next && IsShown(user, next)) place = next.Id;
            else if (await scratch.FindAsync(session, user.UserId, place, part) is { Kind: ScratchRow.FolderKind } temporary) (place, inScratch) = (temporary.Id, true);
            else return new Spot { Path = path };
        }
        var spot = new Spot { Path = path, Parent = true, Place = place, InScratch = inScratch };
        var name = path[^1];
        var row = await scratch.FindAsync(session, user.UserId, place, name);
        if (inScratch) return spot with { Scratch = row };
        if (tree.Child(spot.FolderId, name) is { } folder) return IsShown(user, folder) ? spot with { Folder = folder } : spot with { Hidden = true };
        var file = await session.FirstAsync<FileView>($"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.place = @place AND f.name_key = @key", new { place, key = NameKey.Of(name) });
        if (file is not null && !FileReader.IsVisible(user.Access, file)) return spot with { Hidden = true };
        if (row is { Kind: ScratchRow.Gone }) return file?.Id == row.FileId && file is not null ? spot with { Gone = row } : spot with { File = file };
        return file is not null ? spot with { File = file } : spot with { Scratch = row };
    }

    private static bool IsShown(DriveUser user, FolderNode folder) => user.Access.HasFolder(folder.Id, FolderRight.See) || user.Access.IsPassage(folder.Id);

    private DriveItem? ItemOf(DriveUser user, Spot spot)
    {
        if (spot.Path.Count == 0) return new DriveItem { Path = spot.Path, Folder = true, InLibrary = true, Id = "", CreatedAt = DateTimeOffset.UnixEpoch, ModifiedAt = DateTimeOffset.UnixEpoch };
        if (spot.Folder is { } folder) return Show(spot.Path, folder);
        if (spot.File is { } file) return Show(user, spot.Path, file);
        return spot.Scratch is { } row ? Show(spot.Path, row) : null;
    }

    private static DriveItem Show(IReadOnlyList<string> path, FolderNode folder) => new() { Path = path, Folder = true, InLibrary = true, Id = folder.Id, CreatedAt = folder.CreatedAt, ModifiedAt = folder.UpdatedAt };

    /// <summary>Der eigene Zwischenstand, sonst die neueste Fassung, die die Person sehen darf.</summary>
    private static DriveItem Show(DriveUser user, IReadOnlyList<string> path, FileView file)
    {
        var item = new DriveItem { Path = path, Folder = false, InLibrary = true, Id = file.Id, CreatedAt = file.CreatedAt, Size = file.LatestSize, ContentSha256 = file.LatestContent, ModifiedAt = file.LatestCreated };
        if (IsWorking(user, file)) return item with { Size = file.LockSize ?? 0, ContentSha256 = file.LockContent, ModifiedAt = file.LockSaved ?? file.LatestCreated };
        if (SeesLatest(user, file)) return item;
        return item with { Size = file.PublishedSize ?? 0, ContentSha256 = file.PublishedContent, ModifiedAt = file.PublishedCreated ?? file.LatestCreated };
    }

    private static DriveItem Show(IReadOnlyList<string> path, ScratchRow row) => new()
    {
        Path = path, Folder = row.Kind == ScratchRow.FolderKind, InLibrary = false, Id = row.Id, Size = row.Size, ContentSha256 = row.ContentSha256, CreatedAt = row.CreatedAt, ModifiedAt = row.UpdatedAt, Blank = row.Kind == ScratchRow.Blank,
    };

    private static string PlaceOf(DriveItem folder) => folder.Id;

    private async Task<IReadOnlyList<DriveItem>> ChildrenAsync(DbSession session, LibraryTree tree, DriveUser user, DriveItem folder)
    {
        var place = PlaceOf(folder);
        var rows = await scratch.InAsync(session, user.UserId, place);
        IReadOnlyList<string> At(string name) => [.. folder.Path, name];
        if (!folder.InLibrary) return [.. rows.Select(s => Show(At(s.Name), s))];

        var (where, args) = FileReader.Visible(user.Access);
        args.Add("place", place);
        var found = await session.QueryAsync<FileView>($"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.place = @place AND {where} ORDER BY f.name_key", args);
        var gone = rows.Where(s => s.Kind == ScratchRow.Gone).Select(s => s.FileId).ToHashSet(StringComparer.Ordinal);
        var shown = tree.Children(place.Length == 0 ? null : place).Where(n => IsShown(user, n)).Select(n => Show(At(n.Name), n)).Concat(found.Where(f => !gone.Contains(f.Id)).Select(f => Show(user, At(f.Name), f))).ToList();
        var taken = shown.Select(i => NameKey.Of(i.Name)).ToHashSet(StringComparer.Ordinal);
        shown.AddRange(rows.Where(s => s.Kind != ScratchRow.Gone && !taken.Contains(s.NameKey)).Select(s => Show(At(s.Name), s)));
        return shown;
    }

    private Task<Spot> FindAsync(DriveUser user, IReadOnlyList<string> path, CancellationToken ct) => db.ReadAsync(async r => await ResolveAsync(r, await trees.GetAsync(r), user, path), ct);

    private async Task<DriveItem> ItemAsync(DriveUser user, IReadOnlyList<string> path, CancellationToken ct) => ItemOf(user, await FindAsync(user, path, ct)) ?? throw CommonErrors.NotFound.Error();

    /// <summary>Stelle für eine Änderung: Der Ordner ist da, das Recht reicht, die Bedingungen stimmen, und keine fremde Sperre steht im Weg.</summary>
    private async Task<Spot> ForWriteAsync(DriveUser user, IReadOnlyList<string> path, DriveConditions conditions, CancellationToken ct, IEnumerable<string>? tokens = null)
    {
        var spot = await FindAsync(user, path, ct);
        if (!spot.Parent) throw new DriveNoParentException();
        await CheckAsync(user, spot, conditions, ct);
        if (path.Count > 0 && (!spot.IsFolder || !spot.Exists)) RequireWrite(user, spot);
        await RequireOpenAsync(user, spot, ct);
        if (await LockOfAsync(user, spot, ct) is { } held && !(tokens ?? conditions.Tokens).Contains(held.Token)) throw ClientErrors.Locked.With(("name", spot.Name));
        return spot;
    }

    private static void RequireWrite(DriveUser user, Spot spot)
    {
        if (spot.InScratch) return;
        // Wer den Ordner nur als Durchgang sieht, bekäme sonst „nicht vorhanden“ für etwas, das er gerade geöffnet hat.
        if (!user.Access.HasFolder(spot.FolderId, FolderRight.Write)) throw CommonErrors.Forbidden.Error();
    }

    /// <summary>
    /// Was ein Abgleich hier angelegt hat, ändert niemand über das Laufwerk. Schon das Sperren, der leere Platzhalter und das Beiseitelegen
    /// scheitern: Programme öffnen dann schreibgeschützt, statt erst beim Speichern zu scheitern. Hilfsdateien daneben bleiben erlaubt.
    /// </summary>
    private async Task RequireOpenAsync(DriveUser user, Spot spot, CancellationToken ct)
    {
        if (protection is null || spot.InScratch || spot.IsFolder && spot.Exists || spot.File is null && spot.Gone is null && (spot.Name.Length == 0 || DriveNames.IsHelper(spot.Name) || DriveNames.IsHelperFolder(spot.Name))) return;
        await db.ReadAsync(async r =>
        {
            var file = spot.File ?? (spot.Gone is { FileId: { } gone } ? await r.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @gone", new { gone }) : null);
            if (file is not null) await protection.RequireFileAsync(r, user.Access, file);
            else await protection.RequireFolderAsync(r, user.Access, spot.FolderId, spot.Name);
            return true;
        }, ct);
    }

    private Task<LockRow?> LockOfAsync(DriveUser user, Spot spot, CancellationToken ct) => db.ReadAsync(async r => spot.IsFolder || !spot.Parent ? null
        : (spot.File?.Id ?? spot.Gone?.FileId) is { } fileId ? await locks.OfFileAsync(r, fileId) : await locks.OfPlaceAsync(r, user.UserId, spot.Place, spot.Name), ct);

    private async Task CheckAsync(DriveUser user, Spot spot, DriveConditions conditions, CancellationToken ct)
    {
        var tag = ItemOf(user, spot)?.Tag;
        if (conditions.Match.Count > 0 && !(spot.Exists && (conditions.Match.Contains("*") || conditions.Match.Contains(tag)))) throw new DrivePreconditionException();
        if (conditions.NoneMatch.Count > 0 && spot.Exists && (conditions.NoneMatch.Contains("*") || conditions.NoneMatch.Contains(tag))) throw new DrivePreconditionException();
        if (conditions.Lists.Count == 0) return;
        foreach (var list in conditions.Lists)
        {
            var (at, own) = (spot, tag);
            if (list.Path is { } path && !path.SequenceEqual(spot.Path, StringComparer.Ordinal))
            {
                at = await FindAsync(user, path, ct);
                own = ItemOf(user, at)?.Tag;
            }
            var held = await LockOfAsync(user, at, ct);
            if (list.Conditions.All(c => (c.Token is { } token ? held is not null && held.UserId == user.UserId && held.Token == token : c.Tag == own && own is not null) != c.Not)) return;
        }
        throw new DrivePreconditionException();
    }

    /// <summary>Merkt sich den Grund, wenn es nicht geht: Die meisten Programme zeigen nur „konnte nicht gespeichert werden“.</summary>
    private async Task<T> TryAsync<T>(DriveUser user, IReadOnlyList<string> path, string action, Func<Task<T>> run, CancellationToken ct)
    {
        try
        {
            return await run();
        }
        catch (ApiException ex) when (ex.Status is >= 400 and < 500 && ex.Code != CommonErrors.NotFound.Code && ex.Code != ClientErrors.Locked.Code && path.Count > 0 && !DriveNames.IsHelper(path[^1]) && !DriveNames.IsHelperFolder(path[^1]) && !DriveNames.IsTrash(path[^1]))
        {
            await refusals.AddAsync(user.UserId, user.Device, string.Join('/', path), action, DriveRefusals.Cause(ex), ct);
            throw;
        }
    }

    private sealed class PropertyRow
    {
        public string TargetId { get; set; } = "";
        public string Namespace { get; set; } = "";
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
    }
}
