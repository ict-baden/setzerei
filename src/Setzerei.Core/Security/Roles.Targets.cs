// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Security;

/// <summary>Rechte einer Rolle an einem Ordner oder einer Druckergruppe, vom Ziel aus gesehen.</summary>
public sealed record TargetRole<T> where T : struct, Enum
{
    /// <summary>Rolle.</summary>
    public required string RoleId { get; init; }

    /// <summary>Name der Rolle.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel des Namens einer unveränderten mitgelieferten Rolle.</summary>
    public string? NameKey { get; init; }

    /// <summary>Die Administratorrolle darf immer alles; hier gibt es nichts einzustellen.</summary>
    public required bool Administrator { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public required string Status { get; init; }

    /// <summary>Zahl der Mitglieder.</summary>
    public required int MemberCount { get; init; }

    /// <summary>Was ohne eigene Ausnahme gilt.</summary>
    public required IReadOnlyList<T> Inherited { get; init; }

    /// <summary>Knoten, von dem das kommt; <c>null</c> = Vorgabe der Rolle.</summary>
    public NamedRef? InheritedFrom { get; init; }

    /// <summary>Eigene Ausnahme an diesem Ziel; <c>null</c> = keine. An der Wurzel die Vorgabe der Rolle.</summary>
    public IReadOnlyList<T>? Own { get; init; }

    /// <summary>Fassung der Rolle.</summary>
    public required int Version { get; init; }
}

/// <summary>Neue Rechte einer Rolle an einem Ziel; <paramref name="Rights"/> <c>null</c> entfernt die Ausnahme.</summary>
public sealed record TargetRoleInput<T>(string RoleId, int Version, IReadOnlyList<T>? Rights) where T : struct, Enum;

internal sealed partial class RoleService
{
    /// <summary>Alle Rollen mit ihren Rechten an einem Ordner; <c>null</c> = Wurzel.</summary>
    public async Task<IReadOnlyList<TargetRole<FolderRight>>> FolderRolesAsync(IAccess access, string? folderId, CancellationToken ct = default)
    {
        access.Require(Permissions.RolesManage);
        return await db.ReadAsync(r => FolderRolesAsync(r, folderId), ct);
    }

    /// <summary>Ändert die Rechte mehrerer Rollen an einem Ordner in einem Schritt. Es gelten dieselben Regeln wie beim Ändern der Rolle selbst.</summary>
    public async Task<IReadOnlyList<TargetRole<FolderRight>>> SetFolderRolesAsync(IAccess access, string? folderId, IReadOnlyList<TargetRoleInput<FolderRight>> roles, CancellationToken ct = default)
    {
        access.Require(Permissions.RolesManage);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            if (folderId is not null && (await loader.TreeAsync(tx, HierarchyKind.Folder, null)).Find(folderId) is null) throw CommonErrors.NotFound.Error();
            if (folderId is null && roles.Any(r => r.Rights is null)) new Validation().Add("roles", "common.required").ThrowIfInvalid();
            foreach (var change in roles.DistinctBy(r => r.RoleId))
            {
                var current = (await DetailAsync(tx, change.RoleId)).FolderRights;
                var wanted = folderId is null ? current with { Default = change.Rights! }
                    : current with { Overrides = [.. (current.Overrides ?? []).Where(o => o.Id != folderId), .. change.Rights is null ? [] : new[] { new RoleOverride<FolderRight>(folderId, null, change.Rights) }] };
                await UpdateCoreAsync(tx, access, change.RoleId, new RoleInput { FolderRights = wanted }, change.Version);
            }
            return await FolderRolesAsync(tx, folderId);
        }, ct);
    }

    private async Task<IReadOnlyList<TargetRole<FolderRight>>> FolderRolesAsync(DbSession session, string? folderId)
    {
        var tree = await loader.TreeAsync(session, HierarchyKind.Folder, null);
        if (folderId is not null && tree.Find(folderId) is null) throw CommonErrors.NotFound.Error();
        var rows = await session.QueryAsync<Row>("SELECT r.*, (SELECT COUNT(*) FROM security_role_members m WHERE m.role_id = r.id) AS member_count FROM security_roles r ORDER BY r.name_key, r.id");
        var overrides = (await session.QueryAsync<TargetRow>("SELECT role_id, target_id, rights FROM security_role_overrides WHERE target_kind = 'folder'")).ToLookup(o => o.RoleId);
        return [.. rows.Select(role =>
        {
            var own = overrides[role.Id].ToDictionary(o => o.TargetId, o => o.Rights, StringComparer.Ordinal);
            var source = folderId is null ? null : tree.PathUp(folderId).Skip(1).FirstOrDefault(n => own.ContainsKey(n.Id));
            return new TargetRole<FolderRight>
            {
                RoleId = role.Id, Name = role.Name, NameKey = RoleNames.KeyOf(role.BuiltIn, role.NameCustomized), Administrator = role.IsAdministrator, Status = role.Status, MemberCount = role.MemberCount, Version = role.Version,
                Inherited = Read(source is null ? role.FolderDefault : own[source.Id]), InheritedFrom = source is null ? null : new NamedRef(source.Id, source.Name),
                Own = folderId is null ? Read(role.FolderDefault) : own.TryGetValue(folderId, out var rights) ? Read(rights) : null,
            };
        })];

        static IReadOnlyList<FolderRight> Read(string text) => RightsCatalog.FolderRights(RightsText.Folder(text));
    }

    private sealed class TargetRow
    {
        public string RoleId { get; set; } = "";
        public string TargetId { get; set; } = "";
        public string Rights { get; set; } = "[]";
    }
}
