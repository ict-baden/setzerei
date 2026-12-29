// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Prüft den Schreibschutz des Abgleichs vor jeder Änderung; ohne Abgleich gibt es keinen.</summary>
internal static class Protections
{
    /// <summary>Wirft, wenn der Ordner geschützt ist.</summary>
    public static async Task RequireFolderAsync(this ILibraryProtection? protection, DbSession session, IAccess access, string? folderId, string? name = null)
    {
        if (folderId is null) return;
        await protection.RequireFoldersAsync(session, access, [folderId], _ => name ?? "");
    }

    /// <summary>Wirft, wenn einer der Ordner geschützt ist.</summary>
    public static async Task RequireFoldersAsync(this ILibraryProtection? protection, DbSession session, IAccess access, IReadOnlyCollection<string> folderIds, Func<string, string> nameOf)
    {
        if (protection is null || access.Actor.Kind == ActorKind.System || folderIds.Count == 0) return;
        foreach (var (id, found) in await protection.FoldersAsync(session, folderIds)) throw protection.Refusal(found, nameOf(id));
    }

    /// <summary>Wirft, wenn die Datei geschützt ist.</summary>
    public static async Task RequireFileAsync(this ILibraryProtection? protection, DbSession session, IAccess access, FileRow file)
    {
        if (await protection.OfAsync(session, access, file) is { } refusal) throw refusal;
    }

    /// <summary>Fehler, mit dem eine Änderung der Datei abgelehnt würde, oder <c>null</c>.</summary>
    public static async Task<ApiException?> OfAsync(this ILibraryProtection? protection, DbSession session, IAccess access, FileRow file) =>
        protection is null || access.Actor.Kind == ActorKind.System || await protection.FileAsync(session, file.Id, file.FolderId) is not { } found ? null : protection.Refusal(found, file.Name);
}
