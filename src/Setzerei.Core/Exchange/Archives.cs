// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text.Json;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>Auswahl für ein Archiv.</summary>
public sealed record ArchiveRequest
{
    /// <summary>Ordner mit allem darunter.</summary>
    public IReadOnlyList<string> FolderIds { get; init; } = [];

    /// <summary>Einzelne Dateien.</summary>
    public IReadOnlyList<string> FileIds { get; init; } = [];

    /// <summary>Alles; Ordner und Dateien gelten dann nicht.</summary>
    public bool All { get; init; }

    /// <summary>Auch ältere Fassungen.</summary>
    public bool Revisions { get; init; } = true;
}

/// <summary>Verzeichnis eines Archivs. Was von außen kommt, geht nur durch <see cref="Parse"/> hinein.</summary>
internal sealed record ArchiveIndex
{
    /// <summary>Ordner im ZIP mit Verzeichnis und älteren Fassungen.</summary>
    public const string Folder = ".setzerei";

    public const string FileName = Folder + "/archiv.json";

    public const string RevisionFolder = Folder + "/fassungen/";

    /// <summary>Fassung, die dieser Server schreibt; höhere liest er nicht.</summary>
    public const int CurrentFormat = 1;

    /// <summary>So viele Dateien und Ordner fasst ein Archiv.</summary>
    public const int MaxEntries = 100_000;

    /// <summary>So groß darf das Verzeichnis selbst sein, auch wenn die Ablage nur kleinere Dateien annimmt.</summary>
    public const long MaxBytes = 64 * 1024 * 1024;

    public int Format { get; init; } = CurrentFormat;
    public string Server { get; init; } = "";
    public string Version { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public IReadOnlyList<ArchiveFolder> Folders { get; init; } = [];
    public IReadOnlyList<ArchiveFile> Files { get; init; } = [];

    /// <summary>
    /// Liest ein Verzeichnis und prüft jede Angabe, ehe jemand damit arbeitet. Ein beschädigtes oder von Hand verändertes endet mit SET-7540 und
    /// der Stelle, an der es nicht stimmt.
    /// </summary>
    public static ArchiveIndex Parse(byte[] bytes)
    {
        ArchiveIndex index;
        try
        {
            index = JsonSerializer.Deserialize<ArchiveIndex>(bytes, SetzereiJson.Column) ?? throw Broken("$");
        }
        catch (JsonException ex)
        {
            throw Broken(ex.Path ?? "$");
        }
        if (index.Format > CurrentFormat) throw ExchangeErrors.ArchiveInvalid.ForField("file", "exchange.archiveTooNew", ("version", Clip(index.Version, 40) ?? "?"));
        if (index.Format < 1) throw Broken("format");
        if (index.Folders is null || index.Folders.Count > MaxEntries) throw Broken("folders");
        if (index.Files is null || index.Files.Count > MaxEntries) throw Broken("files");
        if (index.Files.Count == 0 && index.Folders.Count == 0) throw Broken("files");
        var places = new HashSet<string>(StringComparer.Ordinal);
        return index with { Server = Clip(index.Server, 200) ?? "", Folders = [.. index.Folders.Select((f, i) => Folder(f, $"folders[{i}]"))], Files = [.. index.Files.Select((f, i) => File(f, $"files[{i}]"))] };

        ArchiveFolder Folder(ArchiveFolder? folder, string at)
        {
            if (folder is null) throw Broken(at);
            Place(folder.Path, at);
            return folder with { Description = Description(folder.Description, at), Tags = Labels(folder.Tags, at) };
        }

        ArchiveFile File(ArchiveFile? file, string at)
        {
            if (file is null) throw Broken(at);
            Place(file.Path, at);
            if (file.Revisions is null || file.Revisions.Count == 0) throw Broken(at + ".revisions");
            var numbers = new HashSet<RevisionNumber>();
            return file with { Description = Description(file.Description, at), Tags = Labels(file.Tags, at), Revisions = [.. file.Revisions.Select((r, i) => Revision(r, numbers, $"{at}.revisions[{i}]"))] };
        }

        ArchiveRevision Revision(ArchiveRevision? revision, HashSet<RevisionNumber> numbers, string at)
        {
            if (revision is null) throw Broken(at);
            if (RevisionNumber.Parse(revision.Number) is not { } number || !numbers.Add(number)) throw Broken(at + ".number");
            if (revision.Sha256 is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigitLower)) throw Broken(at + ".sha256");
            if (revision.Size < 0) throw Broken(at + ".size");
            if (revision.CreatedAt.Year < 1970) throw Broken(at + ".createdAt");
            if (revision.PublishedAt?.Year < 1970) throw Broken(at + ".publishedAt");
            return revision with { Comment = Clip(revision.Comment, 2000), Author = Clip(revision.Author, 200), Publisher = Clip(revision.Publisher, 200) };
        }

        // Datei und Ordner desselben Namens lägen am selben Platz.
        void Place(string? path, string at)
        {
            if (path is null || path != string.Join('/', LibraryNames.Split(path)) || !ImportStage.IsLibraryPath(path) || !places.Add(NameKey.Of(path))) throw Broken(at + ".path");
        }

        static string? Description(string? text, string at)
        {
            var validation = new Validation();
            var description = validation.Text("description", text, 1000, multiline: true);
            return validation.Ok ? description : throw Broken(at + ".description");
        }

        static IReadOnlyList<string> Labels(IReadOnlyList<string>? tags, string at)
        {
            var validation = new Validation();
            foreach (var tag in tags ?? throw Broken(at + ".tags")) validation.Required("tags", tag, 50);
            return validation.Ok && tags.Count <= 30 ? tags : throw Broken(at + ".tags");
        }

        static string? Clip(string? text, int max) => text is null ? null : string.Concat(text.Where(c => !char.IsControl(c) || c is '\n' or '\t')) is var clean && clean.Length > max ? clean[..max] : clean;

        static ApiException Broken(string at) => ExchangeErrors.ArchiveInvalid.With(("detail", $"{FileName}: {at}"));
    }
}

/// <summary>Ordner im Archiv.</summary>
internal sealed record ArchiveFolder(string Path, string? Description)
{
    public IReadOnlyList<string> Tags { get; init; } = [];
}

/// <summary>Datei im Archiv.</summary>
internal sealed record ArchiveFile
{
    public string Path { get; init; } = "";
    public string? Description { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool Retired { get; init; }

    /// <summary>Fassungen, älteste zuerst; die letzte liegt unter dem Pfad der Datei.</summary>
    public IReadOnlyList<ArchiveRevision> Revisions { get; init; } = [];
}

/// <summary>Fassung im Archiv.</summary>
internal sealed record ArchiveRevision
{
    public string Number { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }
    public string? Comment { get; init; }
    public string? Author { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string? Publisher { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Galt beim Export als freigegeben.</summary>
    public bool Published { get; init; }
}

/// <summary>Gibt Teile der Ablage als ZIP mit Verzeichnis, Fassungen und Eigenschaften heraus.</summary>
internal sealed class ArchiveService(Db db, LibraryTrees trees, IContentStore contents, ISettings settings, IAuditLog audit, Clock clock)
{
    /// <summary>Geplantes Archiv.</summary>
    internal sealed record Plan(ArchiveIndex Index, string Name);

    /// <summary>Stellt zusammen, was der Handelnde lesen darf. Entwürfe kommen nur mit, wo er sie sieht.</summary>
    public async Task<Plan> PlanAsync(IAccess access, ArchiveRequest request, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        if (!request.All && request.FolderIds.Count == 0 && request.FileIds.Count == 0) throw new Validation().Add("folderIds", "exchange.nothingChosen").ToException();
        var server = (await settings.GetAsync<GeneralSettings>(ct)).InstanceName;
        var plan = await db.SnapshotAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            var chosen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in request.All ? [] : request.FolderIds.Distinct())
            {
                if (tree.Find(id) is null) throw CommonErrors.NotFound.Error();
                access.RequireFolder(id, FolderRight.Read);
                chosen.UnionWith(tree.Down(id).Select(n => n.Id));
            }
            var folders = tree.Nodes.Where(n => (request.All || chosen.Contains(n.Id)) && access.HasFolder(n.Id, FolderRight.Read)).ToDictionary(n => n.Id, n => tree.PathOf(n.Id));
            var files = new Dictionary<string, FileRow>(StringComparer.Ordinal);
            foreach (var chunk in folders.Keys.Chunk(5000))
                foreach (var file in await r.QueryAsync<FileRow>("SELECT * FROM library_files WHERE folder_id {IN ids} AND trash_id IS NULL", new { ids = JsonList.Of(chunk) })) files[file.Id] = file;
            if (request.All && access.HasFolder(null, FolderRight.Read)) foreach (var file in await r.QueryAsync<FileRow>("SELECT * FROM library_files WHERE place = '' AND trash_id IS NULL")) files[file.Id] = file;
            foreach (var id in request.All ? [] : request.FileIds.Distinct()) files[id] = await FileReader.LoadAsync(r, access, id);
            if (Math.Max(files.Count, folders.Count) > ArchiveIndex.MaxEntries) throw LibraryErrors.TooMuch.With(("max", ArchiveIndex.MaxEntries));

            var revisions = new List<RevisionRow>();
            var tags = new List<TagRow>();
            foreach (var chunk in files.Keys.Chunk(2000))
            {
                var ids = JsonList.Of(chunk);
                revisions.AddRange(await r.QueryAsync<RevisionRow>("SELECT * FROM library_revisions WHERE file_id {IN ids} ORDER BY file_id, position", new { ids }));
                tags.AddRange(await r.QueryAsync<TagRow>("SELECT target_id, name FROM library_tags WHERE target_kind = 'file' AND target_id {IN ids} ORDER BY name_key", new { ids }));
            }
            var byFile = revisions.ToLookup(v => v.FileId);
            var tagged = tags.ToLookup(t => t.TargetId, t => t.Name);
            var result = new List<ArchiveFile>();
            foreach (var file in files.Values.Where(f => access.HasFolder(f.FolderId, FolderRight.Read)))
            {
                var drafts = access.HasFolder(file.FolderId, FolderRight.ReadDrafts);
                var visible = byFile[file.Id].Where(v => drafts || v.Id == file.PublishedId).ToList();
                if (visible.Count == 0) continue;
                if (!request.Revisions) visible = [visible[^1]];
                result.Add(new ArchiveFile
                {
                    Path = tree.PathOf(file.FolderId, file.Name), Description = file.Description, Tags = [.. tagged[file.Id]], Retired = file.Retired,
                    Revisions =
                    [
                        .. visible.Select(v => new ArchiveRevision
                        {
                            Number = v.Number, Sha256 = v.ContentSha256, Size = v.Size, Comment = v.Comment, Author = NameOf(v.CreatedBy), CreatedAt = v.CreatedAt, Publisher = NameOf(v.PublishedBy), PublishedAt = v.PublishedAt, Published = v.Id == file.PublishedId,
                        }),
                    ],
                });
            }
            var labels = new List<TagRow>();
            foreach (var chunk in folders.Keys.Chunk(5000)) labels.AddRange(await r.QueryAsync<TagRow>("SELECT target_id, name FROM library_tags WHERE target_kind = 'folder' AND target_id {IN ids} ORDER BY name_key", new { ids = JsonList.Of(chunk) }));
            var folderTags = labels.ToLookup(t => t.TargetId, t => t.Name);
            return new ArchiveIndex
            {
                Server = server, Version = ProductInfo.Version, CreatedAt = clock.Now,
                Folders = [.. folders.OrderBy(f => f.Value, StringComparer.OrdinalIgnoreCase).Select(f => new ArchiveFolder(f.Value, tree.Find(f.Key)!.Description) { Tags = [.. folderTags[f.Key]] })], Files = [.. result.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)],
            };
        }, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("exchange", "archive.exported") { Details = new { files = plan.Files.Count, revisions = plan.Files.Sum(f => f.Revisions.Count), all = request.All } }, ct);
        return new Plan(plan, $"setzerei-ablage-{clock.Now:yyyy-MM-dd}.zip");

        static string? NameOf(string? principal) => PrincipalRef.FromColumn(principal)?.Name is { Length: > 0 } name ? name : null;
    }

    /// <summary>Schreibt das ZIP fortlaufend; im Speicher liegt immer nur eine Datei. Das Verzeichnis steht am Anfang.</summary>
    public async Task WriteAsync(Plan plan, Stream target, CancellationToken ct = default)
    {
        await using var zip = await ZipArchive.CreateAsync(target, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
        await PutAsync(zip, ArchiveIndex.FileName, plan.Index.CreatedAt, JsonSerializer.SerializeToUtf8Bytes(plan.Index, SetzereiJson.Column), ct);
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in plan.Index.Files)
        {
            await PutAsync(zip, file.Path, file.Revisions[^1].CreatedAt, await ReadAsync(file.Revisions[^1].Sha256, ct), ct);
            foreach (var revision in file.Revisions.SkipLast(1)) if (written.Add(revision.Sha256)) await PutAsync(zip, ArchiveIndex.RevisionFolder + revision.Sha256, revision.CreatedAt, await ReadAsync(revision.Sha256, ct), ct);
        }
    }

    private async Task<byte[]> ReadAsync(string sha, CancellationToken ct) => await contents.GetAsync(sha, ct) ?? throw CommonErrors.NotFound.Error();

    private static async Task PutAsync(ZipArchive zip, string path, DateTimeOffset at, byte[] bytes, CancellationToken ct)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
        entry.LastWriteTime = at.Year < 1980 ? new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero) : at;
        await using var stream = await entry.OpenAsync(ct);
        await stream.WriteAsync(bytes, ct);
    }

    private sealed class TagRow
    {
        public string TargetId { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
