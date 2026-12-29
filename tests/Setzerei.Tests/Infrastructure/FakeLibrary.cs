// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Tests;

/// <summary>Ablage im Speicher für Tests anderer Module: Dateien nach Pfad, Inhalt und Verwendung.</summary>
internal sealed class FakeLibrary : ILibrary, ILibraryContent, ILibraryUsage
{
    private readonly Dictionary<string, (LibraryFileRef File, byte[] Bytes)> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Antwort auf die Frage, wo etwas verwendet wird.</summary>
    public List<(string Kind, string Name, LibraryFileRef File)> Usage { get; } = [];

    /// <summary>Legt eine Datei ab.</summary>
    public LibraryFileRef Add(string path, byte[] bytes, string? folderId = null)
    {
        var file = new LibraryFileRef { Id = Ids.New(), Name = Path.GetFileName(path), Path = path, FolderId = folderId, Kind = LibraryFileKind.Data, Revision = "1.0" };
        _files[path] = (file, bytes);
        return file;
    }

    /// <summary>Nimmt eine Datei weg.</summary>
    public void Remove(string path) => _files.Remove(path);

    public Task<LibraryFileRef> FindAsync(IAccess access, string fileIdOrPath, CancellationToken ct = default) =>
        Task.FromResult(Find(fileIdOrPath) is { } found && access.HasFolder(found.File.FolderId, FolderRight.See) ? found.File : throw CommonErrors.NotFound.Error());

    public Task<LibraryContent?> ReadAsync(string fileId, CancellationToken ct = default) =>
        Task.FromResult(Find(fileId) is { } found ? new LibraryContent(found.File, "r1", found.Bytes) : null);

    public Task<IReadOnlyList<LibraryFileRef>> OfAsync(string kind, IReadOnlyCollection<string> names, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<LibraryFileRef>>([.. Usage.Where(u => u.Kind == kind && names.Contains(u.Name, StringComparer.OrdinalIgnoreCase)).Select(u => u.File)]);

    public Task<TemplateFile> GetForPrintAsync(IAccess access, string fileIdOrPath, string? revision = null, TemplateUse use = TemplateUse.Print, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<Page<LibraryFileRef>> TemplatesAsync(IAccess access, string? query = null, string? folderId = null, int limit = 100, string? cursor = null, CancellationToken ct = default, string? sort = null) => throw new NotSupportedException();

    public Task<RevisionRef?> RevisionAsync(DbSession session, string revisionId) => throw new NotSupportedException();

    public Task<IReadOnlyDictionary<string, LibraryFileRef>> GetAsync(IReadOnlyCollection<string> fileIds, CancellationToken ct = default) => throw new NotSupportedException();

    private (LibraryFileRef File, byte[] Bytes)? Find(string idOrPath) => _files.Values.Where(f => f.File.Id == idOrPath || f.File.Path.Equals(idOrPath, StringComparison.OrdinalIgnoreCase)).Select(f => ((LibraryFileRef, byte[])?)f).FirstOrDefault();
}
