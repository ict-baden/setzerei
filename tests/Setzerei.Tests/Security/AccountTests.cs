// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Security;

/// <summary>Benutzer, Gruppen, Rollen und die Regeln, wer wem was geben darf.</summary>
public sealed class AccountTests
{
    [DbTheory]
    public async Task Users_groups_and_roles_through_the_api(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var role = await admin.PostAsync("/roles", new { name = "Leitstand", permissions = new[] { "history.viewAll" }, printerGroupRights = new { @default = new[] { "control" } } }).Ok(HttpStatusCode.Created);
        Assert.Equal($"/api/v1/roles/{role["id"]}", role.Headers["Location"]);
        Assert.Equal("\"1\"", role.Headers["ETag"]);
        Assert.Contains("see", role["printerGroupRights"]!["default"]!.AsArray().Select(r => (string)r!)); // setzt „sehen“ voraus
        var group = await admin.PostAsync("/groups", new { name = "Schicht 1", roleIds = new[] { (string)role["id"]! } }).Ok(HttpStatusCode.Created);
        var user = await admin.PostAsync("/users", new { userName = "lena", displayName = "Lena Mai", email = "lena@example.com", password = SetzereiFixture.Password, groupIds = new[] { (string)group["id"]! } }).Ok(HttpStatusCode.Created);
        var path = $"/users/{user["id"]}";

        await admin.PatchAsync(path, new { displayName = "x" }).Fails(CommonErrors.VersionRequired);
        await admin.PatchAsync(path, new { displayName = "x" }, ("If-Match", "\"7\"")).Fails(CommonErrors.Changed);
        var changed = await admin.PatchAsync(path, new { displayName = "Lena Maier", description = "Frühschicht" }, ("If-Match", "\"1\"")).Ok();
        Assert.Equal(2, (int)changed["version"]!);
        Assert.Equal("Anna Admin", (string)changed["updatedBy"]!["name"]!);
        Assert.Equal(2, (int)(await admin.PatchAsync(path, new { version = 2, displayName = "Lena Maier" }).Ok())["version"]!); // nichts geändert

        await admin.PostAsync("/users", new { userName = "LENA", password = SetzereiFixture.Password }).Fails(CommonErrors.NameTaken);
        await admin.PostAsync("/groups", new { name = " schicht  1" }).Fails(CommonErrors.NameTaken);
        await admin.PostAsync("/roles", new { name = "LEITSTAND" }).Fails(CommonErrors.NameTaken);
        await admin.PostAsync("/users", new { userName = "x", password = SetzereiFixture.Password, roleIds = new[] { "fehlt" } }).Fails(CommonErrors.Invalid);

        var access = await admin.GetAsync($"{path}/access").Ok();
        var origin = access["roles"]!.AsArray().Single()!;
        Assert.False((bool)origin["direct"]!);
        Assert.Equal("Schicht 1", (string)origin["viaGroups"]![0]!["name"]!);
        Assert.Contains("history.viewAll", access["permissions"]!.AsArray().Select(p => (string)p!["key"]!));

        Assert.Equal("lena", (string)(await admin.GetAsync($"/users?filter.role={role["id"]}").Ok())["items"]![0]!["userName"]!);
        Assert.Equal("lena", (string)(await admin.GetAsync($"/users?filter.group={group["id"]}&q=maier früh").Ok())["items"]![0]!["userName"]!);
        var report = await admin.GetAsync("/users/report?format=csv&language=en").Ok();
        Assert.Contains("lena,Lena Maier,local", report.Text);
        Assert.Contains("Schicht 1", report.Text);
        var book = Xlsx.Read((await admin.GetAsync("/users/report?format=xlsx&language=en").Ok()).Bytes, 100);
        Assert.Contains(book, r => r.Values.Contains("Lena Maier"));

        await admin.PostAsync("/users/bulk", new { action = "zaubern", ids = new[] { (string)user["id"]! } }).Fails(CommonErrors.Invalid);
        var bulk = (await admin.PostAsync("/users/bulk", new { action = "lock", ids = new[] { (string)user["id"]!, "fehlt", server.AdminId } }).Ok())["results"]!.AsArray();
        Assert.Equal([null, "SET-1004", "SET-1031"], bulk.Select(b => (string?)b!["error"]?["code"]));

        await admin.DeleteAsync($"/groups/{group["id"]}", ("If-Match", "\"1\"")).Ok(HttpStatusCode.NoContent);
        await admin.DeleteAsync($"/roles/{role["id"]}", ("If-Match", "\"1\"")).Ok(HttpStatusCode.NoContent);
        await admin.DeleteAsync(path, ("If-Match", "\"3\"")).Ok(HttpStatusCode.NoContent);
        await admin.GetAsync(path).Fails(CommonErrors.NotFound);
        Assert.Contains("lena", (await admin.GetAsync("/audit?filter.action=user.deleted").Ok()).Text);
    }

    [DbTheory]
    public async Task There_is_always_an_administrator(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var (users, roles, groups) = (server.Get<UserService>(), server.Get<RoleService>(), server.Get<GroupService>());
        var role = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        var admin = await users.GetAsync(server.System, server.AdminId);
        Assert.True(admin.LastAdministrator);
        var none = new Optional<IReadOnlyList<string>>([], true);
        await users.UpdateAsync(server.System, admin.Id, new UserUpdate { RoleIds = none }, admin.Version).Throws(SecurityErrors.LastAdministrator);
        await users.UpdateAsync(server.System, admin.Id, new UserUpdate { Status = "locked" }, admin.Version).Throws(SecurityErrors.LastAdministrator);
        await users.DeleteAsync(server.System, admin.Id, admin.Version).Throws(SecurityErrors.LastAdministrator);
        await roles.RemoveMemberAsync(server.System, role, new MemberRef(PrincipalKind.User, admin.Id)).Throws(SecurityErrors.LastAdministrator);
        await roles.UpdateAsync(server.System, role, new RoleInput { Status = "disabled" }, 1).Throws(SecurityErrors.AdministratorFixed);
        await roles.DeleteAsync(server.System, role, 1).Throws(SecurityErrors.RoleBuiltIn);

        // Administrator nur noch über eine Gruppe: Auch deren Änderungen sind geschützt.
        var group = await groups.CreateAsync(server.System, new GroupInput { Name = "IT", MemberIds = new Optional<IReadOnlyList<string>>([admin.Id], true), RoleIds = new Optional<IReadOnlyList<string>>([role], true) });
        admin = await users.GetAsync(server.System, admin.Id);
        await users.UpdateAsync(server.System, admin.Id, new UserUpdate { RoleIds = none }, admin.Version);
        await groups.UpdateAsync(server.System, group.Id, new GroupInput { Status = "disabled" }, group.Version).Throws(SecurityErrors.LastAdministrator);
        await groups.RemoveMemberAsync(server.System, group.Id, admin.Id).Throws(SecurityErrors.LastAdministrator);
        await groups.DeleteAsync(server.System, group.Id, group.Version).Throws(SecurityErrors.LastAdministrator);
        Assert.True((await server.Get<IAccessFactory>().ForUserAsync(admin.Id))!.IsAdministrator);
    }

    [DbTheory]
    public async Task Two_administrators_cannot_remove_each_other_at_the_same_time(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var users = server.Get<UserService>();
        var role = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        for (var round = 0; round < 5; round++)
        {
            var one = await users.GetAsync(server.System, server.AdminId);
            var two = await users.CreateAsync(server.System, new UserCreate { UserName = $"zwei{round}", Password = SetzereiFixture.Password, RoleIds = [role] });
            var results = await Task.WhenAll(new[] { one, two }.Select(u => Task.Run(async () =>
            {
                try
                {
                    await users.UpdateAsync(server.System, u.Id, new UserUpdate { RoleIds = new Optional<IReadOnlyList<string>>([], true) }, u.Version);
                    return null;
                }
                catch (ApiException ex)
                {
                    return ex.Code;
                }
            })));
            Assert.Equal([null, SecurityErrors.LastAdministrator.Code], results.Order());
            one = await users.GetAsync(server.System, one.Id);
            if (one.Roles.Count == 0) await users.UpdateAsync(server.System, one.Id, new UserUpdate { RoleIds = new Optional<IReadOnlyList<string>>([role], true) }, one.Version);
            two = await users.GetAsync(server.System, two.Id);
            await users.DeleteAsync(server.System, two.Id, two.Version);
        }
    }

    [DbTheory]
    public async Task Nobody_gives_or_takes_more_than_he_has(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var keeper = await server.SignInWithAsync(Permissions.UsersManage, Permissions.RolesManage, Permissions.ApiClientsManage, Permissions.HistoryViewOwn);
        var administrator = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        var self = (string)(await keeper.GetAsync("/me").Ok())["id"]!;

        await keeper.PostAsync("/users", new { userName = "x1", password = SetzereiFixture.Password, roleIds = new[] { administrator } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/groups", new { name = "x2", roleIds = new[] { administrator } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/api-clients", new { name = "x3", roleIds = new[] { administrator } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/roles", new { name = "x4", permissions = new[] { "operations.system" } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/roles", new { name = "x5", folderRights = new { @default = new[] { "read" } } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync($"/roles/{administrator}/members", new { members = new[] { new { kind = "user", id = self } } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync($"/roles/{administrator}/duplicate", new { name = "Kopie" }).Fails(SecurityErrors.CannotGrant);
        await keeper.PutAsync($"/users/{server.AdminId}/password", new { password = "Uebernahme-1234" }).Fails(SecurityErrors.CannotGrant);
        await keeper.DeleteAsync($"/users/{server.AdminId}", ("If-Match", "\"1\"")).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/roles", new { name = "x6", permissions = new[] { "history.viewOwn", "users.view" } }).Ok();

        // Über eine Gruppe mit mehr Rechten geht es auch nicht.
        var group = await server.Get<GroupService>().CreateAsync(server.System, new GroupInput { Name = "IT", RoleIds = new Optional<IReadOnlyList<string>>([administrator], true) });
        await keeper.PostAsync($"/groups/{group.Id}/members", new { ids = new[] { self } }).Fails(SecurityErrors.CannotGrant);
        Assert.False((bool)(await keeper.GetAsync("/me").Ok())["administrator"]!);
    }

    [DbTheory]
    public async Task Folder_and_printer_group_rights_inherit_until_an_exception(DatabaseKind kind)
    {
        var tree = new TestTree();
        await using var server = await SetzereiFixture.StartAsync(kind, services: s => s.AddSingleton<IHierarchySource>(tree).AddSingleton<IHierarchySource>(new TestPrinterTree()));
        var (roles, factory) = (server.Get<RoleService>(), server.Get<IAccessFactory>());
        var user = await server.CreateUserAsync("lena");
        var role = await roles.CreateAsync(server.System, new RoleInput
        {
            Name = "Werk",
            FolderRights = new RoleTree<FolderRight>([FolderRight.Read], [new("kunden", null, [FolderRight.Write, FolderRight.Print]), new("geheim", null, []), new("offen", null, [FolderRight.See])]),
            PrinterGroupRights = new RoleTree<PrinterRight>([], [new("halle1", null, [PrinterRight.Print])]),
            Members = new Optional<IReadOnlyList<MemberRef>>([new MemberRef(PrincipalKind.User, user.Id)], true),
        });
        var access = (await factory.ForUserAsync(user.Id))!;
        Assert.True(access.HasFolder(null, FolderRight.Read));
        Assert.False(access.HasFolder(null, FolderRight.Write));
        Assert.True(access.HasFolder("a", FolderRight.See));
        Assert.True(access.HasFolder("a", FolderRight.Write)); // unter „kunden“
        Assert.False(access.HasFolder("geheim", FolderRight.See));
        Assert.False(access.HasFolder("tief", FolderRight.Read));
        Assert.True(access.HasFolder("offen", FolderRight.See)); // Ausnahme unter der Ausnahme
        Assert.True(access.IsPassage("geheim")); // sonst käme man nicht zu „offen“
        Assert.False(access.IsPassage("tief"));
        Assert.Throws<ApiException>(() => access.RequireFolder("geheim", FolderRight.Read));
        var scope = access.Folders(FolderRight.Write);
        Assert.False(scope.All || scope.Root);
        Assert.Equal(["a", "kunden"], scope.Ids.Order());
        Assert.True(access.HasPrinterGroup("linie", PrinterRight.Print));
        Assert.False(access.HasPrinterGroup("halle2", PrinterRight.See));

        var view = (await server.Get<UserService>().AccessAsync(server.System, user.Id)).Folders;
        Assert.Equal(["geheim", "kunden", "offen"], view.Overrides.Select(o => o.Id).Order());

        // Eine zweite Rolle ergänzt, sie nimmt nichts weg.
        var second = await roles.CreateAsync(server.System, new RoleInput
        {
            Name = "Zusatz", FolderRights = new RoleTree<FolderRight>([], [new("geheim", null, [FolderRight.Read])]), Members = new Optional<IReadOnlyList<MemberRef>>([new MemberRef(PrincipalKind.User, user.Id)], true),
        });
        access = (await factory.ForUserAsync(user.Id))!;
        Assert.True(access.HasFolder("tief", FolderRight.Read) && access.HasFolder("a", FolderRight.Write));

        // Ein verschobener Ordner bekommt sofort die Rechte des neuen Orts.
        tree.Move("tief", "kunden");
        await server.Db.WriteAsync(tx => server.Get<IStamps>().BumpAsync(tx, HierarchyStamps.Folders));
        access = (await factory.ForUserAsync(user.Id))!;
        Assert.True(access.HasFolder("tief", FolderRight.Write));

        await server.Db.WriteAsync(tx => server.Get<IRightsMaintenance>().TargetsDeletedAsync(tx, HierarchyKind.Folder, ["geheim"]));
        Assert.Empty((await roles.GetAsync(server.System, second.Id)).FolderRights.Overrides!);
        await roles.UpdateAsync(server.System, role.Id, new RoleInput { FolderRights = new RoleTree<FolderRight>([], [new("gibtesnicht", null, [])]) }, role.Version).Throws(CommonErrors.Invalid);
    }

    [DbTheory]
    public async Task Built_in_roles_exist_can_be_changed_and_keep_their_state(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var list = (await admin.GetAsync("/roles").Ok())["items"]!.AsArray();
        Assert.Equal(BuiltInRoles.All.Order(), list.Select(r => (string)r!["builtIn"]!).Order());
        var id = await server.BuiltInRoleAsync(BuiltInRoles.Viewer);
        var role = await admin.PatchAsync($"/roles/{id}", new { version = 1, name = "Gast", permissions = new[] { "overview.view" } }).Ok();
        Assert.Null((string?)role["nameKey"]);
        await admin.DeleteAsync($"/roles/{id}", ("If-Match", "\"2\"")).Fails(SecurityErrors.RoleBuiltIn);
        await server.RestartAsync();
        var again = await (await server.SignInAsync()).GetAsync($"/roles/{id}").Ok();
        Assert.Equal("Gast", (string)again["name"]!);
        Assert.Equal(["overview.view"], again["permissions"]!.AsArray().Select(p => (string)p!));
    }

    [DbTheory]
    public async Task Roles_are_searched_and_sorted_by_the_name_in_the_language_of_the_reader(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.PostAsync("/roles", new { name = "Buchhaltung" }).Ok();
        foreach (var language in ProductInfo.Languages)
        {
            var texts = server.Get<ITexts>();
            string Shown(System.Text.Json.Nodes.JsonNode role) => (string?)role["nameKey"] is { } key ? texts.Get(language, key) : (string)role["name"]!;
            var all = (await admin.GetAsync("/roles?limit=2", ("Accept-Language", language)).Ok());
            var names = all["items"]!.AsArray().Select(r => Shown(r!)).ToList();
            while ((string?)all["next"] is { } next)
            {
                all = await admin.GetAsync($"/roles?limit=2&cursor={Uri.EscapeDataString(next)}", ("Accept-Language", language)).Ok();
                names.AddRange(all["items"]!.AsArray().Select(r => Shown(r!)));
            }
            Assert.Equal(7, names.Count);
            Assert.Equal(names.OrderBy(NameKey.Of, StringComparer.Ordinal), names);
            var viewer = texts.Get(language, "security.role.viewer");
            var found = (await admin.GetAsync($"/roles?q={Uri.EscapeDataString(viewer)}", ("Accept-Language", language)).Ok())["items"]!.AsArray();
            Assert.Contains(found, r => (string?)r!["builtIn"] == "viewer");
            Assert.All(found, r => Assert.Contains(viewer, Shown(r!), StringComparison.OrdinalIgnoreCase)); // „Viewer“ steckt auch in „Reviewer“
        }
    }

    [DbTheory]
    public async Task Only_one_of_two_changes_to_the_same_state_wins(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var groups = server.Get<GroupService>();
        var group = await groups.CreateAsync(server.System, new GroupInput { Name = "Lager" });
        var codes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => CodeOf(() => groups.UpdateAsync(server.System, group.Id, new GroupInput { Description = $"Stand {i}" }, group.Version)))));
        Assert.Equal(1, codes.Count(c => c is null));
        Assert.All(codes.OfType<string>(), c => Assert.Equal(CommonErrors.Changed.Code, c));

        codes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => CodeOf(() => groups.CreateAsync(server.System, new GroupInput { Name = "Versand" })))));
        Assert.Equal(1, codes.Count(c => c is null));
        Assert.All(codes.OfType<string>(), c => Assert.Equal(CommonErrors.NameTaken.Code, c));
        Assert.True((await server.Get<AuditChain>().VerifyAsync()).Ok);
    }

    [DbTheory]
    public async Task Pickers_find_and_resolve_people_and_groups(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var lena = await server.CreateUserAsync("lena");
        await server.Get<GroupService>().CreateAsync(server.System, new GroupInput { Name = "Lenas Team" });
        var admin = await server.SignInAsync();
        var found = (await admin.GetAsync("/principals?q=lena").Ok())["items"]!.AsArray();
        Assert.Equal(["group", "user"], found.Select(f => (string)f!["kind"]!).Order());
        Assert.Single((await admin.GetAsync("/principals?q=lena&kind=user").Ok())["items"]!.AsArray());
        await admin.GetAsync("/principals?kind=tier").Fails(CommonErrors.BadRequest);
        var resolved = await admin.PostAsync("/principals/resolve", new { names = new[] { "LENA", "lenas team", "niemand" } }).Ok();
        Assert.Equal(2, resolved["found"]!.AsArray().Count);
        Assert.Equal(["niemand"], resolved["missing"]!.AsArray().Select(m => (string)m!));

        var directory = server.Get<IPrincipalDirectory>();
        Assert.Equal("Name lena", (await directory.GetAsync([lena.Id, "fehlt"]))[lena.Id].Name);
        var role = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        Assert.Equal([server.AdminId], (await directory.UsersInRolesAsync([role])).Select(u => u.Id));
    }

    [Fact]
    public async Task An_account_can_be_rescued_from_the_console()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var users = server.Get<UserService>();
        var user = await server.CreateUserAsync("lena");
        await users.UpdateAsync(server.System, user.Id, new UserUpdate { Status = "locked" }, user.Version);
        await users.ResetFromConsoleAsync("Lena", "Gerettet-Wort-1", makeAdministrator: true);
        var client = await server.SignInAsync("lena", "Gerettet-Wort-1");
        await client.GetAsync("/users").Fails(SecurityErrors.PasswordChangeRequired);
        Assert.Equal(["admin", "lena"], await users.AdministratorNamesAsync());
        await users.ResetFromConsoleAsync("niemand", "Gerettet-Wort-1", false).Throws(CommonErrors.NotFound);
    }

    private static async Task<string?> CodeOf(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (ApiException ex)
        {
            return ex.Code;
        }
    }

    private sealed class TestTree : IHierarchySource
    {
        private Dictionary<string, string?> _parents = new() { ["kunden"] = null, ["a"] = "kunden", ["geheim"] = null, ["tief"] = "geheim", ["offen"] = "geheim" };

        public HierarchyKind Kind => HierarchyKind.Folder;

        public void Move(string id, string? parent) => _parents = new(_parents) { [id] = parent };

        public Task<IReadOnlyList<HierarchyNode>> LoadAsync(DbSession session) => Task.FromResult<IReadOnlyList<HierarchyNode>>([.. _parents.Select(p => new HierarchyNode(p.Key, p.Value, p.Key.ToUpperInvariant()))]);
    }

    private sealed class TestPrinterTree : IHierarchySource
    {
        public HierarchyKind Kind => HierarchyKind.PrinterGroup;

        public Task<IReadOnlyList<HierarchyNode>> LoadAsync(DbSession session) => Task.FromResult<IReadOnlyList<HierarchyNode>>([new("halle1", null, "Halle 1"), new("linie", "halle1", "Linie"), new("halle2", null, "Halle 2")]);
    }
}
