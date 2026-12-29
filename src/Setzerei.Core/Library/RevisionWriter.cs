// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Library;

/// <summary>Veröffentlichte Revision setzen und wieder wegnehmen, ohne die Freigabe zu kennen.</summary>
internal sealed class RevisionPublishing(ISettings settings, IAuditLog audit, IEventHub events, Clock clock) : IRevisionPublishing
{
    /// <inheritdoc/>
    public async Task<string> PublishAsync(DbTx tx, Actor actor, string revisionId)
    {
        var (file, revision) = await LoadAsync(tx, revisionId);
        var old = revision.Number;
        if (revision.Minor > 0 && (await settings.GetAsync<LibrarySettings>(tx)).Numbering == RevisionNumbering.MajorMinor)
        {
            revision.Major = await tx.ScalarAsync<int>("SELECT MAX(major) FROM library_revisions WHERE file_id = @FileId", new { revision.FileId }) + 1;
            revision.Minor = 0;
            await tx.ExecuteOneAsync("UPDATE library_revisions SET major = @Major, minor = 0 WHERE id = @Id", new { revision.Id, revision.Major });
        }
        await SetAsync(tx, actor, file, revision.Id);
        await RecordAsync(tx, actor, file, "file.published", revision.Number, old);
        return revision.Number;
    }

    /// <inheritdoc/>
    public async Task WithdrawAsync(DbTx tx, Actor actor, string revisionId)
    {
        var (file, revision) = await LoadAsync(tx, revisionId);
        if (file.PublishedId != revisionId) return;
        await tx.ExecuteOneAsync("UPDATE library_files SET published_id = NULL, version = version + 1 WHERE id = @Id", new { file.Id });
        await RecordAsync(tx, actor, file, "file.withdrawn", revision.Number, null);
    }

    /// <summary>Veröffentlicht ohne Ablauf: Die Nummer bleibt, im Verlauf steht schon das Anlegen der Revision.</summary>
    public Task PublishQuietlyAsync(DbTx tx, Actor actor, FileRow file, string revisionId) => SetAsync(tx, actor, file, revisionId);

    private async Task SetAsync(DbTx tx, Actor actor, FileRow file, string revisionId)
    {
        await tx.ExecuteOneAsync("UPDATE library_revisions SET published_at = COALESCE(published_at, @now), published_by = COALESCE(published_by, @by) WHERE id = @revisionId",
            new { revisionId, now = clock.UnixMs, by = actor.ToRef().ToColumn() });
        await tx.ExecuteOneAsync("UPDATE library_files SET published_id = @revisionId, version = version + 1 WHERE id = @Id", new { file.Id, revisionId });
        file.PublishedId = revisionId;
        file.Version++;
    }

    private static async Task<(FileRow File, RevisionRow Revision)> LoadAsync(DbTx tx, string revisionId)
    {
        var revision = await tx.FirstAsync<RevisionRow>("SELECT * FROM library_revisions WHERE id = @revisionId", new { revisionId }) ?? throw LibraryErrors.RevisionNotFound.Error();
        await tx.ExecuteAsync("UPDATE library_files SET version = version WHERE id = @FileId", new { revision.FileId }); // sperrt die Zeile
        return ((await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @FileId", new { revision.FileId }))!, revision);
    }

    private async Task RecordAsync(DbTx tx, Actor actor, FileRow file, string action, string number, string? from)
    {
        await audit.AppendAsync(tx, actor, new AuditEntry("library", action) { Target = new AuditTarget("file", file.Id, file.Name), Details = new { revision = number, from = from == number ? null : from } });
        LibraryEvents.File(events, clock, tx, file, action == "file.withdrawn" ? "withdrawn" : "published", actor);
    }
}

/// <summary>Meldungen an die Oberfläche.</summary>
internal static class LibraryEvents
{
    public const string Topic = "library";

    /// <summary>Etwas an einer Datei hat sich geändert. <paramref name="actor"/> steht in der Liste der Änderungen.</summary>
    public static void File(IEventHub events, Clock clock, DbTx tx, FileRow file, string change, Actor actor)
    {
        events.PublishAfter(tx, Topic, new { type = "file", id = file.Id, folderId = file.FolderId, change }, Scope(file.FolderId));
        LibraryChangeLog.Note(tx, file, change, actor, clock);
    }

    /// <summary>Etwas an einem Ordner hat sich geändert. <paramref name="before"/> ist er am alten Ort, wenn er umgezogen ist: Wer ihn nur dort sah, erfährt es auch.</summary>
    public static void Folder(IEventHub events, Clock clock, DbTx tx, string id, string? parentId, string name, string change, Actor actor, FolderNode? before = null)
    {
        events.PublishAfter(tx, Topic, new { type = "folder", id, folderId = parentId, change });
        if (before is not null) LibraryChangeLog.NoteFolder(tx, id, before.ParentId, before.Name, change, actor, clock, departed: true);
        LibraryChangeLog.NoteFolder(tx, id, parentId, name, change, actor, clock);
    }

    public static void Trash(IEventHub events, DbTx tx) => events.PublishAfter(tx, Topic, new { type = "trash" }, new EventScope { Permission = Security.Permissions.LibraryTrashView });

    private static EventScope? Scope(string? folderId) => folderId is null ? null : new EventScope { FolderId = folderId };
}

/// <summary>Nummer, die eine übernommene Revision an ihrer Quelle hatte.</summary>
internal readonly record struct RevisionNumber(int Major, int Minor)
{
    /// <summary>Liest <c>1.3</c>; <c>null</c>, wenn es keine Nummer ist.</summary>
    public static RevisionNumber? Parse(string? text) => text is not null && RevisionRow.TryParse(text, out var major, out var minor) && major is >= 1 and < 1_000_000 && minor < 1_000_000 ? new RevisionNumber(major, minor) : null;

    /// <summary>Höher als die andere.</summary>
    public bool IsAbove(RevisionNumber other) => Major > other.Major || (Major == other.Major && Minor > other.Minor);
}

/// <summary>Legt Revisionen an. Alle Wege zu neuem Inhalt führen hierüber, damit Zählung, Freigabe und Verlauf überall gleich sind.</summary>
internal sealed class RevisionWriter(ContentIntake intake, RevisionPublishing publishing, ISettings settings, Clock clock, IApprovalGate? gate = null)
{
    /// <summary>Verweis auf eine Revision für die Freigabe.</summary>
    public static RevisionRef RefOf(FileRow file, RevisionRow revision) => new(file.Id, revision.Id, file.FolderId, revision.ContentSha256, PrincipalRef.FromColumn(revision.CreatedBy)?.Id);

    /// <summary>Neue Datei mit erster Revision; <paramref name="number"/> behält die Nummer der Quelle.</summary>
    public async Task<(FileRow File, RevisionRow Revision)> CreateAsync(DbTx tx, Security.IAccess access, string? folderId, string name, IntakeContent content, RevisionOrigin origin, string? comment, string? source = null, RevisionNumber? number = null)
    {
        // Kopiert wird nur, was in der Ablage schon angenommen ist.
        if (origin != RevisionOrigin.Copied) await RequireCommandsAsync(tx, access, content, null);
        var by = access.Actor.ToRef().ToColumn();
        var revision = await NewAsync(tx, content, origin, comment, source, by);
        (revision.Major, revision.Minor, revision.Position) = (number?.Major ?? 1, number?.Minor ?? 0, 1);
        var file = new FileRow
        {
            Id = Ids.New(), FolderId = folderId, Name = name, Kind = EnumText.Of(LibraryNames.KindOf(name)), LatestId = revision.Id, CreatedAt = clock.Now, CreatedBy = by, UpdatedAt = clock.Now, UpdatedBy = by, Version = 1,
        };
        revision.FileId = file.Id;
        await tx.ExecuteAsync(
            """
            INSERT INTO library_files (id, folder_id, place, name, name_key, kind, latest_id, created_at, created_by, updated_at, updated_by, version)
            VALUES (@Id, @FolderId, @place, @Name, @nameKey, @Kind, @LatestId, @now, @by, @now, @by, 1)
            """, new { file.Id, file.FolderId, place = LibraryNames.Place(folderId), file.Name, nameKey = NameKey.Of(name), file.Kind, file.LatestId, now = clock.UnixMs, by });
        await FinishAsync(tx, access, file, revision, content);
        return (file, revision);
    }

    /// <summary>Neue Revision einer Datei, deren Zeile die Transaktion gesperrt hat.</summary>
    /// <param name="tx">Transaktion.</param>
    /// <param name="access">Handelnder.</param>
    /// <param name="file">Datei.</param>
    /// <param name="latest">Ihre neueste Revision.</param>
    /// <param name="content">Neuer Inhalt.</param>
    /// <param name="origin">Herkunft.</param>
    /// <param name="comment">Kommentar.</param>
    /// <param name="source">Woraus sie entstand.</param>
    /// <param name="number">Behält die Nummer der Quelle, solange sie höher ist als alle vorhandenen; sonst zählt die Ablage selbst weiter.</param>
    /// <param name="merge">Tritt unter derselben Nummer an die Stelle von <paramref name="latest"/>, die noch niemand benutzt hat.</param>
    public async Task<RevisionRow> AddAsync(DbTx tx, Security.IAccess access, FileRow file, RevisionRow latest, IntakeContent content, RevisionOrigin origin, string? comment, string? source = null, RevisionNumber? number = null, bool merge = false)
    {
        await RequireCommandsAsync(tx, access, content, latest.ContentSha256);
        var library = await settings.GetAsync<LibrarySettings>(tx);
        var by = access.Actor.ToRef().ToColumn();
        var revision = await NewAsync(tx, content, origin, comment, source, by);
        revision.FileId = file.Id;
        revision.Position = latest.Position + 1;
        // Ohne Versionierung ersetzt die neue Revision die letzte – aber nur, wenn die selbst schon ohne entstand. Ein Ablauf braucht immer Revisionen.
        revision.Transient = !library.Versioning && (gate is null || await gate.WorkflowOfAsync(tx, file.FolderId) is null);
        var replace = merge || (revision.Transient && latest.Transient);
        if (merge)
        {
            (revision.MergedSince, revision.Saves) = (latest.MergedSince ?? latest.CreatedAt, latest.Saves + 1);
            if (gate is not null) await gate.RevisionsPurgedAsync(tx, [latest.Id]);
        }
        if (replace) (revision.Major, revision.Minor) = (latest.Major, latest.Minor);
        else if (number is { } wanted && await tx.ScalarAsync<long>("SELECT COUNT(*) FROM library_revisions WHERE file_id = @Id AND (major > @Major OR (major = @Major AND minor >= @Minor))", new { file.Id, wanted.Major, wanted.Minor }) == 0)
            (revision.Major, revision.Minor) = (wanted.Major, wanted.Minor);
        else if (library.Numbering == RevisionNumbering.MajorOnly) revision.Major = await tx.ScalarAsync<int>("SELECT MAX(major) FROM library_revisions WHERE file_id = @Id", new { file.Id }) + 1;
        else
        {
            revision.Major = await tx.ScalarAsync<int>("SELECT MAX(major) FROM library_revisions WHERE file_id = @Id", new { file.Id });
            revision.Minor = await tx.ScalarAsync<int>("SELECT MAX(minor) FROM library_revisions WHERE file_id = @Id AND major = @Major", new { file.Id, revision.Major }) + 1;
        }
        await tx.ExecuteOneAsync("UPDATE library_files SET latest_id = @revisionId, published_id = CASE WHEN published_id = @replaced THEN NULL ELSE published_id END, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id",
            new { file.Id, revisionId = revision.Id, replaced = replace ? latest.Id : "", now = clock.UnixMs, by });
        (file.LatestId, file.UpdatedAt, file.UpdatedBy) = (revision.Id, clock.Now, by);
        file.Version++;
        if (replace) await tx.ExecuteOneAsync("DELETE FROM library_revisions WHERE id = @Id", new { latest.Id });
        await FinishAsync(tx, access, file, revision, content);
        return revision;
    }

    /// <summary>
    /// Eigene Druckerbefehle einer Vorlage gehen unverändert an den Drucker und können ihn verstellen, wie rohe Druckdaten. Neue und geänderte
    /// braucht deshalb dasselbe Recht; wer nur den Rest einer Vorlage ändert, braucht es nicht.
    /// </summary>
    public static async Task RequireCommandsAsync(DbSession session, Security.IAccess access, IntakeContent content, string? latestSha256)
    {
        if (content.PrinterCommands is null || access.Has(Security.Permissions.PrintRaw)) return;
        var known = latestSha256 is null ? null : await session.ScalarAsync<string>("SELECT printer_commands FROM library_contents WHERE content_sha256 = @latestSha256", new { latestSha256 });
        if (known == content.PrinterCommands) return;
        throw TemplateGuard.Refusal([.. (SetzereiJson.Read<List<TemplateIssue>>(content.Issues) ?? []).Where(i => i.Key == "library.issue.printerCommands")], LibraryErrors.PrinterCommands);
    }

    private async Task<RevisionRow> NewAsync(DbTx tx, IntakeContent content, RevisionOrigin origin, string? comment, string? source, string by)
    {
        await intake.PutAsync(tx, content);
        return new RevisionRow
        {
            Id = Ids.New(), ContentSha256 = content.Sha256, Size = content.Size, TemplateHash = content.TemplateHash, Issues = content.Issues, Comment = comment, Origin = EnumText.Of(origin), Source = source, CreatedAt = clock.Now, CreatedBy = by,
        };
    }

    private async Task FinishAsync(DbTx tx, Security.IAccess access, FileRow file, RevisionRow revision, IntakeContent content)
    {
        await tx.ExecuteAsync(
            """
            INSERT INTO library_revisions (id, file_id, position, major, minor, content_sha256, size, template_hash, issues, comment, origin, source, transient, merged_since, saves, created_at, created_by)
            VALUES (@Id, @FileId, @Position, @Major, @Minor, @ContentSha256, @Size, @TemplateHash, @Issues, @Comment, @Origin, @Source, @transient, @MergedSince, @Saves, @now, @CreatedBy)
            """,
            new
            {
                revision.Id, revision.FileId, revision.Position, revision.Major, revision.Minor, revision.ContentSha256, revision.Size, revision.TemplateHash, revision.Issues, revision.Comment, revision.Origin, revision.Source,
                transient = revision.Transient ? 1 : 0, revision.MergedSince, revision.Saves, now = clock.UnixMs, revision.CreatedBy,
            });
        if (gate is null || await gate.RevisionCreatedAsync(tx, access, RefOf(file, revision)) is null) await publishing.PublishQuietlyAsync(tx, access.Actor, file, revision.Id);
        else if (await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @Id", new { file.Id }) is { } current) (file.PublishedId, file.Version) = (current.PublishedId, current.Version);
    }
}
