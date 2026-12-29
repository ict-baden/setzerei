// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security.Oidc;

namespace Setzerei.Core.Security;

/// <summary>Themen der Ereignisse dieses Moduls.</summary>
public static class SecurityTopics
{
    /// <summary>Eigenes Konto: <c>{ change: rights | profile | sessions }</c>.</summary>
    public const string Me = "me";

    /// <summary>Konten, Gruppen, Rollen.</summary>
    public const string Users = "users";

    /// <summary>API-Zugänge.</summary>
    public const string ApiClients = "apiClients";

    /// <summary>Anmeldeanbieter.</summary>
    public const string Providers = "loginProviders";

    /// <summary>Angemeldete Programme und Gerätezugänge.</summary>
    public const string Programs = "programs";

    /// <summary>Intern: Rechte haben sich geändert.</summary>
    internal const string Rights = "security.rights";

    /// <summary>Intern: Sitzungen wurden beendet.</summary>
    internal const string SessionsEnded = "security.sessionsEnded";
}

/// <summary>Dauer der Sitzungen (Einstellung <c>security.sessions</c>).</summary>
public sealed record SessionSettings
{
    /// <summary>Ende nach so vielen Minuten ohne Aktivität.</summary>
    public int IdleMinutes { get; init; } = 60;

    /// <summary>Ende spätestens nach so vielen Stunden.</summary>
    public int MaxHours { get; init; } = 12;
}

/// <summary>Schutz der Anmeldung (Einstellung <c>security.login</c>).</summary>
public sealed record LoginSettings
{
    /// <summary>Fehlversuche je Adresse und Minute.</summary>
    public int AttemptsPerMinute { get; init; } = 20;
}

/// <summary>Angemeldete Programme (Einstellung <c>security.programs</c>).</summary>
public sealed record ProgramSettings
{
    /// <summary>Programme dürfen sich mit dem Konto einer Person anmelden.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Ende nach so vielen Tagen ohne Benutzung.</summary>
    public int IdleDays { get; init; } = 30;

    /// <summary>Ende spätestens nach so vielen Tagen.</summary>
    public int MaxDays { get; init; } = 180;
}

/// <summary>Modul <c>security</c>.</summary>
public sealed class SecurityModule : IModule
{
    /// <inheritdoc/>
    public string Name => "security";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton(sp => MasterKey.Load(options, sp.GetRequiredService<DataFolder>(), sp.GetRequiredService<ILogger<MasterKey>>()));
        services.AddSingleton<ISecretProtector, SecretProtector>();
        services.AddSingleton(_ => new PasswordHasher(options.PasswordIterations));
        services.AddSingleton<PasswordRules>();
        services.AddSingleton<RightsLoader>();
        services.AddSingleton<RightsGuard>();
        services.AddSingleton<AccountStore>();
        services.AddSingleton<LoginThrottle>();
        services.AddSingleton<LoginFailures>();
        services.AddSingleton<SessionService>();
        services.AddSingleton<OidcClient>();
        services.AddSingleton<ProviderService>();
        services.AddSingleton<ILoginProviderSource>(sp => sp.GetRequiredService<ProviderService>());
        services.AddSingleton<AccountSync>();
        services.AddSingleton<DirectorySync>();
        services.AddSingleton<ProgramService>();
        services.AddSingleton<DeviceKeyService>();
        services.AddSingleton<SignInService>();
        services.AddSingleton<IReauthentication>(sp => sp.GetRequiredService<SignInService>());
        services.AddSingleton<ProfileService>();
        services.AddSingleton<UserService>();
        services.AddSingleton<GroupService>();
        services.AddSingleton<RoleService>();
        services.AddSingleton<IRightsMaintenance>(sp => sp.GetRequiredService<RoleService>());
        services.AddSingleton<ApiClientService>();
        services.AddSingleton<SetupService>();
        services.AddSingleton<PrincipalDirectory>();
        services.AddSingleton<IPrincipalDirectory>(sp => sp.GetRequiredService<PrincipalDirectory>());
        services.AddSingleton<IAccessFactory, AccessFactory>();

        services.AddStartupStep<BuiltInRoleStep>();
        services.AddRestoreCleanup<SecurityRestoreCleanup>();
        services.AddScheduledTask<SessionCleanupTask>();
        services.AddScheduledTask<InactiveAccountsTask>();
        services.AddScheduledTask<DirectorySyncTask>();
        services.AddNoticeSource<DirectorySyncNotices>();
        services.AddSecretColumn("security_providers", "secret");
        services.AddMetricSource<SecurityMetrics>();
        services.AddEventTopic(SecurityTopics.Me);
        services.AddEventTopic(SecurityTopics.Users, Permissions.UsersView);
        services.AddEventTopic(SecurityTopics.ApiClients, Permissions.ApiClientsManage);
        services.AddEventTopic(SecurityTopics.Providers, Permissions.UsersAuthentication);
        services.AddEventTopic(SecurityTopics.Programs, Permissions.UsersSessions);

        services.AddSettings(new SettingsSection<SessionSettings>("security.sessions", Permissions.UsersAuthentication)
            .Integer(s => s.IdleMinutes, 5, 1440, "minutes")
            .Integer(s => s.MaxHours, 1, 720, "hours"));
        services.AddSettings(new SettingsSection<PasswordSettings>("security.passwords", Permissions.UsersPasswordPolicy)
            .Integer(s => s.MinLength, 8, 64, "characters")
            .Flag(s => s.RequireMixedCase)
            .Flag(s => s.RequireDigit)
            .Flag(s => s.RequireSymbol)
            .Flag(s => s.ForbidUserName)
            .Flag(s => s.ForbidCommon)
            .Integer(s => s.HistoryCount, 0, 24)
            .Integer(s => s.MaxAgeDays, 0, 3650, "days")
            .Integer(s => s.LockAfterFailures, 0, 100)
            .Integer(s => s.LockMinutes, 0, 1440, "minutes")
            .Integer(s => s.InactiveLockDays, 0, 3650, "days"));
        services.AddSettings(new SettingsSection<LoginSettings>("security.login", Permissions.UsersAuthentication)
            .Integer(s => s.AttemptsPerMinute, 3, 1000));
        services.AddSettings(new SettingsSection<ProgramSettings>("security.programs", Permissions.UsersAuthentication)
            .Flag(s => s.Enabled)
            .Integer(s => s.IdleDays, 1, 365, "days")
            .Integer(s => s.MaxDays, 1, 3650, "days"));
        services.AddSettings(new SettingsSection<DeviceKeySettings>("security.devices", Permissions.UsersAuthentication)
            .Integer(s => s.IdleDays, 1, 3650, "days")
            .Integer(s => s.MaxDays, 1, 3650, "days"));
    }
}

/// <summary>
/// Bremse für Fehlversuche. Anmeldungen zählen je Konto und Adresse und mit höherer Grenze je Adresse: Hinter einer gemeinsamen Adresse
/// bremst einer, der sich vertippt, nicht die anderen aus. Falsche API-Schlüssel zählen getrennt; ein falsch eingerichtetes Programm
/// darf am selben Rechner niemanden an der Anmeldung hindern.
/// </summary>
internal sealed class LoginThrottle(Clock clock, ISettings settings)
{
    /// <summary>So viele Konten dürfen von einer Adresse aus ihre Grenze je Minute ausschöpfen.</summary>
    public const int AccountsPerAddress = 5;

    /// <summary>Falsche Einmalcodes für Computer je Minute und Adresse.</summary>
    public const int ComputerCodesPerAddress = 10;

    /// <summary>Falsche Einmalcodes für Computer je Minute von allen Adressen.</summary>
    public const int ComputerCodesTogether = 100;

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private readonly Throttle _accounts = new(clock, Minute);
    private readonly Throttle _addresses = new(clock, Minute);
    private readonly Throttle _keys = new(clock, Minute);
    private readonly Throttle _setup = new(clock, TimeSpan.FromMinutes(5));
    private readonly Throttle _programs = new(clock, Minute);
    private readonly Throttle _computers = new(clock, Minute);

    /// <summary>Bucht einen Versuch für ein Konto; <paramref name="account"/> ist der eingegebene Name oder die Kennung des Angemeldeten.</summary>
    public async Task<LoginAttempt> EnterAsync(string? address, string account, CancellationToken ct)
    {
        var limit = (await settings.GetAsync<LoginSettings>(ct)).AttemptsPerMinute;
        var from = Networks.CountingKey(address);
        // Erst das Konto: Was schon dort abgewiesen wird, zählt nicht zur Adresse.
        var one = _accounts.Enter($"{from} {(account.Length <= 200 ? NameKey.Of(account) : "")}", limit);
        try
        {
            return new LoginAttempt(one, _addresses.Enter(from, limit * AccountsPerAddress));
        }
        catch (ApiException)
        {
            one.Succeeded();
            throw;
        }
    }

    /// <summary>Zählt einen abgewiesenen API-Schlüssel; wirft 429, wenn es von dieser Adresse zu viele sind.</summary>
    public async Task CountWrongKeyAsync(string? address, CancellationToken ct) =>
        _keys.Enter(Networks.CountingKey(address), (await settings.GetAsync<LoginSettings>(ct)).AttemptsPerMinute);

    /// <summary>Beginn der Anmeldung eines Programms; jede belegt für kurze Zeit einen Code.</summary>
    public async Task EnterProgramAsync(string? address, CancellationToken ct) =>
        _programs.Enter(Networks.CountingKey(address), (await settings.GetAsync<LoginSettings>(ct)).AttemptsPerMinute * AccountsPerAddress);

    /// <summary>Eingabe eines Codes aus einem Programm. Es gibt so viele Codes, dass Raten auch ohne Bremse aussichtslos wäre; so ist es das sicher.</summary>
    public async Task EnterCodeAsync(string userId, CancellationToken ct) => _programs.Enter($"code {userId}", (await settings.GetAsync<LoginSettings>(ct)).AttemptsPerMinute * 2);

    /// <summary>
    /// Bucht die Eingabe eines Einmalcodes für einen Computer, bevor ihn jemand nachschlägt: je Adresse und für alle zusammen, damit auch viele
    /// Adressen gemeinsam nicht schneller raten. Zählt getrennt von falschen Schlüsseln; ein gesperrter Computer am selben Anschluss hindert
    /// keinen neuen. Die Grenzen sind fest: Der Code ist kurz genug, um ihn abzuschreiben, und die Bremse deshalb Teil seiner Sicherheit.
    /// </summary>
    public LoginAttempt EnterComputerCode(string? address)
    {
        var one = _computers.Enter(Networks.CountingKey(address), ComputerCodesPerAddress);
        try
        {
            return new LoginAttempt(one, _computers.Enter("all", ComputerCodesTogether));
        }
        catch (ApiException)
        {
            one.Succeeded();
            throw;
        }
    }

    public Throttle.Attempt EnterSetup(string? address) => _setup.Enter(Networks.CountingKey(address), 10);
}

/// <summary>Gebuchter Anmeldeversuch.</summary>
internal readonly struct LoginAttempt(Throttle.Attempt account, Throttle.Attempt address)
{
    /// <summary>War erfolgreich und zählt nicht.</summary>
    public void Succeeded()
    {
        account.Succeeded();
        address.Succeeded();
    }
}

/// <summary>Regeln beim Ändern von Rechten: nicht über die eigenen hinaus, immer mindestens ein Administrator.</summary>
internal sealed class RightsGuard(IStamps stamps, RightsLoader loader, IEventHub events)
{
    /// <summary>
    /// Beginnt eine Änderung an Konten, Gruppen, Rollen oder Mitgliedschaften. Erhöht den Stand der Rechte; dadurch laufen solche Änderungen
    /// nacheinander, und die Prüfung auf den letzten Administrator sieht keine halbfertigen anderen.
    /// </summary>
    public async Task BeginAsync(DbTx tx)
    {
        await stamps.BumpAsync(tx, RightsLoader.Stamp);
        events.PublishAfter(tx, SecurityTopics.Rights, new { });
    }

    /// <summary>
    /// Zahl der aktiven eigenen Konten mit der Administratorrolle, direkt oder über aktive Gruppen. Konten eines Anmeldeanbieters zählen nicht:
    /// Fällt das Verzeichnis aus, käme sonst niemand mehr hinein.
    /// </summary>
    public static Task<long> AdministratorsAsync(DbSession session, string? exceptUserId = null) => session.ScalarAsync<long>(
        """
        SELECT COUNT(*) FROM security_users u
        WHERE u.status = 'active' AND u.source = 'local' AND u.id <> @except AND EXISTS (
            SELECT 1 FROM security_role_members m JOIN security_roles r ON r.id = m.role_id
            WHERE r.built_in = 'administrator' AND ((m.member_kind = 'user' AND m.member_id = u.id)
                OR (m.member_kind = 'group' AND EXISTS (SELECT 1 FROM security_group_members gm JOIN security_groups g ON g.id = gm.group_id
                    WHERE gm.group_id = m.member_id AND gm.user_id = u.id AND g.status = 'active'))))
        """, new { except = exceptUserId ?? "" });

    /// <summary>Nach der Änderung aufrufen: Es muss noch einen aktiven Administrator mit eigenem Konto geben.</summary>
    public static async Task EnsureAdministratorAsync(DbTx tx)
    {
        if (await AdministratorsAsync(tx) == 0) throw SecurityErrors.LastAdministrator.Error();
    }

    /// <summary>Alle Rollen eines Kontos oder einer Gruppe, auch stillgelegte und über stillgelegte Gruppen: Sie könnten jederzeit wieder gelten.</summary>
    public static Task<IReadOnlyList<string>> AllRoleIdsAsync(DbSession session, PrincipalKind kind, string id) => session.QueryAsync<string>(
        """
        SELECT DISTINCT m.role_id FROM security_role_members m
        WHERE (m.member_kind = @kind AND m.member_id = @id)
           OR (@kind = 'user' AND m.member_kind = 'group' AND m.member_id IN (SELECT group_id FROM security_group_members WHERE user_id = @id))
        """, new { kind = EnumText.Of(kind), id });

    /// <summary>Der Handelnde hat selbst alles, was diese Rollen geben; sonst 403.</summary>
    public async Task RequireCoversRolesAsync(DbTx tx, IAccess access, IReadOnlyCollection<string> roleIds, string? field = null)
    {
        if (access.IsAdministrator || roleIds.Count == 0) return;
        var missing = ((Access)access).Rights.Missing(await loader.OfRolesAsync(tx, roleIds));
        if (missing.Count == 0) return;
        throw field is null ? SecurityErrors.CannotGrant.With(("permissions", missing)) : SecurityErrors.CannotGrant.ForField(field, null, ("permissions", missing));
    }

    /// <summary>Das Konto hat nicht mehr Rechte als der Handelnde; sonst 403.</summary>
    public async Task RequireCoversAsync(DbTx tx, IAccess access, PrincipalKind kind, string id)
    {
        if (!access.IsAdministrator) await RequireCoversRolesAsync(tx, access, await AllRoleIdsAsync(tx, kind, id));
    }
}

/// <summary>Rechte außerhalb einer Anfrage.</summary>
internal sealed class AccessFactory(Db db, RightsLoader loader, Clock clock) : IAccessFactory
{
    public IAccess System(string name = ProductInfo.Name) => new Access(Actor.System(name), EffectiveRights.None, system: true);

    public Task<IAccess?> ForUserAsync(string userId, CancellationToken ct = default) => db.ReadAsync(r => UserAsync(r, userId), ct);

    public Task<IAccess?> ForApiClientAsync(string apiClientId, CancellationToken ct = default) => db.ReadAsync(r => ApiClientAsync(r, apiClientId), ct);

    public async Task<IAccess?> ForAsync(DbSession session, PrincipalRef who) => who switch
    {
        { Kind: ActorKind.System } => System(who.Name),
        { Kind: ActorKind.User, Id: { } id } => await UserAsync(session, id),
        { Kind: ActorKind.ApiClient, Id: { } id } => await ApiClientAsync(session, id),
        _ => null,
    };

    private async Task<IAccess?> UserAsync(DbSession session, string userId)
    {
        var user = await session.FirstAsync<PrincipalRow>("SELECT display_name AS name FROM security_users WHERE id = @userId AND status = 'active'", new { userId });
        return user is null ? null : new Access(new Actor(userId, user.Name, ActorKind.User, null, null), await RightsAsync(session, PrincipalKind.User, userId));
    }

    private async Task<IAccess?> ApiClientAsync(DbSession session, string apiClientId)
    {
        var client = await session.FirstAsync<PrincipalRow>("SELECT name FROM security_api_clients WHERE id = @apiClientId AND status = 'active' AND (expires_at IS NULL OR expires_at > @now)", new { apiClientId, now = clock.UnixMs });
        return client is null ? null : new Access(new Actor(null, client.Name, ActorKind.ApiClient, null, apiClientId), await RightsAsync(session, PrincipalKind.ApiClient, apiClientId));
    }

    /// <summary>In einer Transaktion ohne Zwischenspeicher: Was sie selbst geändert hat, darf nicht als allgemeiner Stand gelten.</summary>
    private async Task<EffectiveRights> RightsAsync(DbSession session, PrincipalKind kind, string id) =>
        session is DbTx ? await loader.LoadFreshAsync(session, kind, id) : await loader.LoadAsync(session, kind, id, await loader.VersionAsync(session));

    private sealed class PrincipalRow
    {
        public string Name { get; set; } = "";
    }
}

/// <summary>Sitzungen, die mit der Sicherung zurückkommen, können inzwischen beendet worden sein; ihre Fehlversuche sind überholt.</summary>
internal sealed class SecurityRestoreCleanup : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await tx.ExecuteAsync("DELETE FROM security_sessions");
        await tx.ExecuteAsync("DELETE FROM security_login_failures");
        await tx.ExecuteAsync("DELETE FROM security_confirmations");
        await tx.ExecuteAsync("DELETE FROM security_programs");
        await tx.ExecuteAsync("DELETE FROM security_device_keys");
        await tx.ExecuteAsync("DELETE FROM security_program_requests");
    }
}

/// <summary>Legt die mitgelieferten Rollen an. Vorhandene bleiben, wie der Verwalter sie eingerichtet hat.</summary>
internal sealed class BuiltInRoleStep(Db db, Clock clock) : IStartupStep
{
    private static readonly FolderRight[] AllFolders = Enum.GetValues<FolderRight>();
    private static readonly PrinterRight[] AllPrinters = Enum.GetValues<PrinterRight>();

    private static readonly IReadOnlyList<Definition> Definitions =
    [
        new(BuiltInRoles.Administrator, "Administrator", [], AllFolders, AllPrinters),
        new(BuiltInRoles.Designer, "Designer",
            [
                Permissions.OverviewView, Permissions.LibraryTrashView, Permissions.LibraryTrashRestore, Permissions.LibraryImport, Permissions.ApprovalView, Permissions.PrintSubmit,
                Permissions.HistoryViewOwn, Permissions.HistoryReprint, Permissions.VariablesView,
                Permissions.ClientConnect, Permissions.ClientDesign, Permissions.ClientEdit, Permissions.ClientPrint, Permissions.ClientForms, Permissions.ClientOptions,
            ],
            [FolderRight.Write, FolderRight.Delete, FolderRight.Print], [PrinterRight.Print]),
        new(BuiltInRoles.Reviewer, "Reviewer", [Permissions.OverviewView, Permissions.ApprovalView, Permissions.ClientConnect], [FolderRight.ReadDrafts], [PrinterRight.See]),
        new(BuiltInRoles.Approver, "Approver",
            [Permissions.OverviewView, Permissions.ApprovalView, Permissions.PrintSubmit, Permissions.HistoryViewAll, Permissions.HistoryViewValues, Permissions.ReportsView, Permissions.ClientConnect],
            [FolderRight.ReadDrafts, FolderRight.Print], [PrinterRight.Print]),
        new(BuiltInRoles.Operator, "Operator",
            [Permissions.OverviewView, Permissions.PrintSubmit, Permissions.HistoryViewOwn, Permissions.HistoryReprint, Permissions.ClientConnect, Permissions.ClientPrint],
            [FolderRight.Read, FolderRight.Print], [PrinterRight.Print]),
        new(BuiltInRoles.Viewer, "Viewer", [Permissions.OverviewView, Permissions.HistoryViewAll, Permissions.ReportsView], [FolderRight.Read], [PrinterRight.See]),
    ];

    public async Task RunAsync(CancellationToken ct)
    {
        if (await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_roles WHERE built_in IS NOT NULL"), ct) == Definitions.Count) return;
        await db.WriteAsync(async tx =>
        {
            foreach (var role in Definitions)
            {
                var id = Ids.New();
                var added = await tx.ExecuteAsync(
                    """
                    INSERT INTO security_roles (id, name, name_key, built_in, name_customized, description_customized, status, folder_default, printer_default, created_at, created_by, updated_at, updated_by, version)
                    VALUES (@id, @Name, @nameKey, @Key, 0, 0, 'active', @folders, @printers, @now, @by, @now, @by, 1) ON CONFLICT DO NOTHING
                    """,
                    new { id, role.Name, nameKey = NameKey.Of(role.Name), role.Key, folders = RightsText.Write(role.Folders), printers = RightsText.Write(role.Printers), now = clock.UnixMs, by = Actor.System().ToRef().ToColumn() });
                if (added == 0) continue;
                foreach (var permission in Permissions.Complete(role.Permissions)) await tx.ExecuteAsync("INSERT INTO security_role_permissions (role_id, permission) VALUES (@id, @permission)", new { id, permission });
            }
        }, ct);
    }

    private sealed record Definition(string Key, string Name, string[] Permissions, FolderRight[] Folders, PrinterRight[] Printers);
}

/// <summary>Räumt abgelaufene Sitzungen, Programme und API-Schlüssel weg.</summary>
internal sealed class SessionCleanupTask(Db db, ISettings settings, Clock clock) : IScheduledTask
{
    public string Name => "security.sessions.cleanup";

    public TimeSpan Interval => TimeSpan.FromMinutes(15);

    public async Task RunAsync(CancellationToken ct)
    {
        var limits = await settings.GetAsync<SessionSettings>(ct);
        var programs = await settings.GetAsync<ProgramSettings>(ct);
        var devices = await settings.GetAsync<DeviceKeySettings>(ct);
        var now = clock.Now;
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM security_programs WHERE last_used_at < @idle OR created_at < @oldest", new { idle = now.AddDays(-programs.IdleDays), oldest = now.AddDays(-programs.MaxDays) });
            await tx.ExecuteAsync("DELETE FROM security_program_requests WHERE expires_at < @now", new { now });
            await DeviceKeyService.CleanupAsync(tx, devices, now);
            await tx.ExecuteAsync($"DELETE FROM security_sessions WHERE id IN (SELECT s.id FROM security_sessions s WHERE NOT {SessionService.Alive} OR s.created_at < @oldest)", new { now, idle = now.AddMinutes(-limits.IdleMinutes), oldest = now.AddHours(-limits.MaxHours) });
            await tx.ExecuteAsync("DELETE FROM security_api_keys WHERE expires_at < @old", new { old = now.AddDays(-30) });
            await LoginFailures.CleanupAsync(tx, now);
        }, ct);
    }
}

/// <summary>Sperrt Konten, die lange niemand benutzt hat (Einstellung <c>inactiveLockDays</c>), nie den letzten Administrator.</summary>
internal sealed class InactiveAccountsTask(Db db, ISettings settings, UserService users, IAccessFactory access, Clock clock, ILogger<InactiveAccountsTask> log) : IScheduledTask
{
    public string Name => "security.accounts.inactive";

    public TimeSpan Interval => TimeSpan.FromHours(12);

    public async Task RunAsync(CancellationToken ct)
    {
        var days = (await settings.GetAsync<PasswordSettings>(ct)).InactiveLockDays;
        if (days == 0) return;
        var old = clock.Now.AddDays(-days);
        var ids = await db.ReadAsync(r => r.QueryAsync<string>(
            "SELECT id FROM security_users WHERE status = 'active' AND activated_at < @old AND COALESCE(last_login_at, 0) < @old ORDER BY COALESCE(last_login_at, 0), id", new { old }), ct);
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await users.LockInactiveAsync(access.System(), id, old, ct);
            }
            catch (ApiException ex)
            {
                log.LogInformation("Unbenutztes Konto {Id} bleibt aktiv: {Reason}", id, ex.Key);
            }
        }
    }
}

/// <summary>Messwerte zu Konten und Sitzungen.</summary>
internal sealed class SecurityMetrics(Db db, SignInService signIn) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        writer.Gauge("setzerei_sessions", "Open browser sessions.", await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_sessions"), ct));
        writer.Counter("setzerei_sign_ins_total", "Sign-in attempts on this node.", signIn.Succeeded, ("result", "success"));
        writer.Counter("setzerei_sign_ins_total", "Sign-in attempts on this node.", signIn.Failed, ("result", "failure"));
    }
}
