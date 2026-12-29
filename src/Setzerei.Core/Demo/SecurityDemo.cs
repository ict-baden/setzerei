// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Demo;

/// <summary>Beispielkonten je mitgelieferter Rolle, zwei Gruppen, ein API-Zugang und eine Mitteilung.</summary>
public sealed class SecurityDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 0;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var db = context.Get<Db>();
        var roles = (await db.ReadAsync(r => r.QueryAsync<Row>("SELECT id, built_in AS name FROM security_roles WHERE built_in IS NOT NULL"), ct)).ToDictionary(r => r.Name, r => r.Id);
        var users = context.Get<UserService>();
        foreach (var (name, displayName, role, description) in new[]
        {
            (DemoAccounts.Administrator, "Anna Berger", BuiltInRoles.Administrator, "IT"),
            (DemoAccounts.Designer, "Greta Lindner", BuiltInRoles.Designer, "Arbeitsvorbereitung"),
            (DemoAccounts.Approver, "Frank Seidel", BuiltInRoles.Approver, "Qualitätssicherung"),
            (DemoAccounts.Operator, "Lena Hoffmann", BuiltInRoles.Operator, "Versand"),
            (DemoAccounts.Viewer, "Viktor Kaiser", BuiltInRoles.Viewer, "Werkleitung"),
        })
        {
            var user = await users.CreateAsync(context.System, new UserCreate
            {
                UserName = name, DisplayName = displayName, Description = description, Email = $"{name}@example.com", Password = DemoAccounts.Password, PasswordChangeRequired = false, RoleIds = [roles[role]],
            }, ct);
            context.UserIds[name] = user.Id;
        }
        var groups = context.Get<GroupService>();
        foreach (var (name, email, members) in new[]
        {
            ("Versand", "versand@example.com", new[] { DemoAccounts.Operator, DemoAccounts.Viewer }),
            ("Qualität", "qualitaet@example.com", [DemoAccounts.Approver, DemoAccounts.Designer]),
        })
        {
            var group = await groups.CreateAsync(context.System, new GroupInput { Name = name, Email = email, MemberIds = new Optional<IReadOnlyList<string>>([.. members.Select(m => context.UserIds[m])], true) }, ct);
            context.GroupIds[name] = group.Id;
        }
        await context.Get<ApiClientService>().CreateAsync(context.System, new ApiClientInput
        {
            Name = "ERP", Description = "Druckt Versandetiketten aus der Auftragsabwicklung", Contact = "it@example.com",
            AllowedNetworks = new Optional<IReadOnlyList<string>>(["127.0.0.1"], true), RoleIds = new Optional<IReadOnlyList<string>>([roles[BuiltInRoles.Operator]], true),
        }, ct);
        await db.WriteAsync(tx => context.Get<ISettings>().UpdateAsync<GeneralSettings>(tx, context.System.Actor, s => s with
        {
            InstanceName = "Werk Süd", DefaultLanguage = "de", TimeZone = "Europe/Berlin", EnvironmentKind = EnvironmentKind.Test, EnvironmentName = "Demo", EnvironmentColor = "#0b7285",
        }), ct);
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
