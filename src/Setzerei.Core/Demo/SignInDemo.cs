// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Security;
using Setzerei.Core.Security.Ldap;
using Setzerei.Core.Security.Oidc;

namespace Setzerei.Core.Demo;

/// <summary>
/// Zwei Anmeldedienste zum Ansehen und angemeldete Programme. Die Dienste sind abgeschaltet, weil es ihre Server nicht gibt: Sonst stünden auf
/// der Anmeldeseite der Demo Wege, die nirgends hinführen.
/// </summary>
public sealed class SignInDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 50;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var admin = await context.AsAsync(DemoAccounts.Administrator, ct);
        var roles = (await context.Get<Db>().ReadAsync(r => r.QueryAsync<Row>("SELECT id, built_in AS name FROM security_roles WHERE built_in IS NOT NULL"), ct)).ToDictionary(r => r.Name, r => r.Id);
        var providers = context.Get<ProviderService>();
        await providers.CreateAsync(admin, new ProviderInput
        {
            Id = "firma", Name = "Firmenkonto", Kind = ProviderKind.Ldap, Enabled = false, Position = 10, CreateUsers = true, RoleIds = new Optional<IReadOnlyList<string>>([roles[BuiltInRoles.Viewer]], true), Secret = "demo-kennwort",
            Ldap = new LdapSettings
            {
                Directory = LdapKind.ActiveDirectory, Servers = ["dc1.werk-sued.example", "dc2.werk-sued.example"], Security = LdapSecurity.Ldaps, Bind = LdapBind.Service, ServiceUser = "svc-setzerei@werk-sued.example",
                BaseDn = "DC=werk-sued,DC=example", TimeoutSeconds = 10, SyncMinutes = 60,
            },
        }, ct);
        await providers.LinkAsync(admin, "firma", new GroupLink { ExternalId = "S-1-5-21-1004336348-1177238915-682003330-1127", Name = "Etiketten Lager", RoleIds = [roles[BuiltInRoles.Operator]] }, ct);
        await providers.LinkAsync(admin, "firma", new GroupLink { ExternalId = "S-1-5-21-1004336348-1177238915-682003330-1131", Name = "Etiketten Gestaltung", RoleIds = [roles[BuiltInRoles.Designer]] }, ct);
        await providers.CreateAsync(admin, new ProviderInput
        {
            Id = "entra", Name = "Microsoft 365", Kind = ProviderKind.Oidc, Enabled = false, Position = 20, CreateUsers = false, Secret = "demo-geheimnis",
            Oidc = new OidcSettings
            {
                Service = OidcKind.EntraId, Issuer = "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0", ClientId = "66666666-7777-8888-9999-aaaaaaaaaaaa", SubjectClaim = "oid",
            },
        }, ct);

        var programs = context.Get<ProgramService>();
        foreach (var (user, device, address, version) in new[] { (DemoAccounts.Designer, "AV-PC-07", "192.0.2.41", "0.9.4"), (DemoAccounts.Operator, "VERSAND-02", "192.0.2.88", "0.9.4"), (DemoAccounts.Administrator, "IT-NB-11", "192.0.2.15", "0.9.5") })
        {
            var started = await programs.StartAsync(new ProgramSignIn { Program = "Plakette", Version = version, Device = device }, address, "http://127.0.0.1:9320", ct);
            await programs.DecideAsync(await context.AsAsync(user, ct), started.UserCode, true, ct);
            await programs.CollectAsync(started.DeviceCode, address, ct);
        }
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
