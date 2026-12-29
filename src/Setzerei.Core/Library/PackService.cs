// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Packt mehrere Dateien und Ordner in ein ZIP.</summary>
internal sealed class PackService(Db db, LibraryTrees trees, FileReader reader, IContentStore contents)
{
    private const int MaxFiles = 5000;
    private const long MaxBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Ein Eintrag im ZIP; ohne Prüfsumme ein leerer Ordner.</summary>
    internal sealed record PackItem(string Path, string? Sha256, DateTimeOffset At);

    /// <summary>
    /// Stellt zusammen, was gepackt wird: je Datei die Revision, die der Handelnde lesen darf. Was er nicht lesen darf, wirft bei
    /// ausdrücklich gewählten Dateien und fehlt in Ordnern.
    /// </summary>
    public Task<IReadOnlyList<PackItem>> PlanAsync(IAccess access, IReadOnlyList<string> fileIds, IReadOnlyList<string> folderIds, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var tree = await trees.GetAsync(r);
        var items = new List<PackItem>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var id in folderIds.Distinct())
        {
            var folder = tree.Find(id) ?? throw CommonErrors.NotFound.Error();
            access.RequireFolder(id, FolderRight.Read);
            var root = await FreeAsync(folder.Name, false);
            foreach (var node in tree.Down(id).Where(n => access.HasFolder(n.Id, FolderRight.Read)))
            {
                var path = root + tree.PathOf(node.Id)[tree.PathOf(id).Length..];
                items.Add(new PackItem(path + "/", null, node.UpdatedAt));
                foreach (var file in (await TransferService.FilesInAsync(r, [node])).Where(f => FileReader.IsVisible(access, f))) await AddAsync(file, $"{path}/{file.Name}");
            }
        }
        foreach (var id in fileIds.Distinct())
        {
            var file = await FileReader.LoadAsync(r, access, id);
            access.RequireFolder(file.FolderId, FolderRight.Read);
            await AddAsync(file, await FreeAsync(file.Name, true));
        }
        return (IReadOnlyList<PackItem>)items;

        async Task AddAsync(FileRow file, string path)
        {
            var revision = await reader.RevisionAsync(r, access, file, null);
            bytes += revision.Size;
            if (items.Count >= MaxFiles || bytes > MaxBytes) throw LibraryErrors.TooMuch.With(("max", MaxFiles));
            items.Add(new PackItem(path, revision.ContentSha256, revision.CreatedAt));
        }

        // Gleiche Namen aus verschiedenen Ordnern (Suchtreffer) bekommen eine laufende Nummer.
        async Task<string> FreeAsync(string name, bool extension)
        {
            var free = await LibraryNames.FreeAsync(name, extension, n => Task.FromResult(used.Contains(n)));
            used.Add(free);
            return free;
        }
    }, ct);

    /// <summary>Schreibt das ZIP fortlaufend; im Speicher liegt immer nur eine Datei.</summary>
    public async Task WriteAsync(IReadOnlyList<PackItem> items, Stream target, CancellationToken ct = default)
    {
        await using var zip = await ZipArchive.CreateAsync(target, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
        foreach (var item in items)
        {
            var entry = zip.CreateEntry(item.Path, CompressionLevel.Fastest);
            entry.LastWriteTime = item.At;
            if (item.Sha256 is null) continue;
            await using var stream = await entry.OpenAsync(ct);
            await stream.WriteAsync(await contents.GetAsync(item.Sha256, ct) ?? throw CommonErrors.NotFound.Error(), ct);
        }
    }
}
