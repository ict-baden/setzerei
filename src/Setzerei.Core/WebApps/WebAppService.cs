// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.WebApps;

/// <summary>Anwendungen verwalten: anlegen, ändern, veröffentlichen, zurückziehen, Berechtigte.</summary>
internal sealed class WebAppService(
    Db db, WebAppChecks checks, WebAppGate gate, ILibrary library, IAccessFactory factory, IPrincipalDirectory principals, IMailQueue mail, IAuditLog audit, IEventHub events, Clock clock)
{
    /// <summary>Bekommen mindestens so viele Personen auf einmal Zugang, muss das jemand bestätigen.</summary>
    public const int ConfirmFrom = 20;

    private const int MaxMembers = 1000;
    private const int MaxMails = 500;

    private static readonly ListDefinition Apps = new ListDefinition("a.*, (SELECT COUNT(*) FROM webapps_members m WHERE m.app_id = a.id) AS member_count", "webapps_apps a", "a.id")
        .Text("name", "a.name", "a.name_key").Time("updatedAt", "a.updated_at").Time("publishedAt", "a.published_at", nullable: true)
        .Token("state", "(CASE WHEN a.published IS NULL THEN 'draft' WHEN a.enabled = 1 THEN 'active' ELSE 'withdrawn' END)")
        .Related("member", "EXISTS (SELECT 1 FROM webapps_members x WHERE x.app_id = a.id AND x.member_id {0})")
        .Search("a.name", "COALESCE(a.description, '')").DefaultSort("name");

    // ---- Lesen ----

    public async Task<Page<WebAppItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsView);
        var page = await db.ReadAsync(r => Apps.PageAsync<AppRow>(r, query), ct);
        var sources = page.Items.ToDictionary(a => a.Id, a => (a.PublishedDefinition ?? a.DraftDefinition).Sources);
        var files = await library.GetAsync([.. sources.Values.SelectMany(s => s).Where(s => s.Kind == WebAppSourceKind.File).Select(s => s.Id).Distinct()], ct);
        var folders = await checks.FoldersAsync([.. sources.Values.SelectMany(s => s).Where(s => s.Kind == WebAppSourceKind.Folder).Select(s => s.Id).Distinct()], ct);
        return page.Select(a => Item(a, a.MemberCount, sources[a.Id].Any(s => s.Kind == WebAppSourceKind.File ? !files.ContainsKey(s.Id) : !folders.Contains(s.Id))));
    }

    public async Task<WebAppDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsView);
        var (app, members) = await db.ReadAsync(async r => (await AppRow.LoadAsync(r, id), await MembersAsync(r, id)), ct);
        var draft = app.DraftDefinition;
        var references = await checks.ReferencesAsync(access, draft, members.SelectMany(m => m.Printers), ct);
        IReadOnlyList<WebAppHint> hints = [.. WebAppChecks.Hints(draft, references, await checks.VariablesAsync(draft, ct)), .. await checks.AssetHintsAsync(access, draft, ct)];
        var item = Item(app, members.Count, hints.Any(h => h.Text.Key is "webapps.hint.fileMissing" or "webapps.hint.folderMissing"));
        return new WebAppDetail
        {
            Id = item.Id, Name = item.Name, Description = item.Description, State = item.State, Changed = item.Changed, Members = item.Members, Broken = item.Broken, UpdatedAt = item.UpdatedAt, UpdatedBy = item.UpdatedBy,
            PublishedAt = item.PublishedAt, PublishedBy = item.PublishedBy, PublishedNumber = item.PublishedNumber, Version = item.Version,
            Draft = draft, Published = app.PublishedDefinition, MemberList = await NamedAsync(members, ct), References = references, Hints = hints,
        };
    }

    /// <summary>Felder der Vorlagen, auch zu einem Entwurf, der noch nicht gespeichert ist.</summary>
    public Task<WebAppVariables> VariablesAsync(IAccess access, IReadOnlyList<WebAppSource> sources, bool drafts, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        var validation = new Validation();
        var definition = WebAppRules.Clean(new WebAppDefinition { Sources = sources, Drafts = drafts }, validation, "draft");
        validation.ThrowIfInvalid();
        return VisibleAsync();

        async Task<WebAppVariables> VisibleAsync()
        {
            // Sonst ließen sich Vorlagen ausforschen, die der Fragende nicht sehen darf.
            await checks.RequireVisibleAsync(access, definition, ct);
            return await checks.VariablesAsync(definition, ct);
        }
    }

    /// <summary>Felder der Vorlagen im gespeicherten Entwurf.</summary>
    public async Task<WebAppVariables> VariablesAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsView);
        return await checks.VariablesAsync((await db.ReadAsync(r => AppRow.LoadAsync(r, id), ct)).DraftDefinition, ct);
    }

    /// <summary>Rollen, denen man eine Anwendung geben kann. Wer Anwendungen verwaltet, muss dafür nicht die Rollen verwalten dürfen.</summary>
    public async Task<IReadOnlyList<RoleRef>> RolesAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        var ids = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM security_roles WHERE status = 'active' ORDER BY name_key, id"), ct);
        var roles = await principals.RolesAsync([.. ids], ct);
        return [.. ids.Select(id => roles.GetValueOrDefault(id)).OfType<RoleRef>()];
    }

    /// <summary>Was für eine Person wirklich gilt, nach dem Entwurf.</summary>
    public async Task<WebAppEffective> EffectiveAsync(IAccess access, string id, string userId, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsView);
        var person = await factory.ForUserAsync(userId, ct) ?? throw CommonErrors.NotFound.Error();
        var (app, members) = await db.ReadAsync(async r => (await AppRow.LoadAsync(r, id), await WebAppGate.MembersAsync(r, person, id)), ct);
        var open = await gate.TryAsync(person, app, members, ct);
        var names = (await NamedAsync(members, ct)).ToDictionary(m => (m.Kind, m.Id));
        var values = open.Definition.Fields.Where(f => f.Value is not null && !open.Values.ContainsKey(f.Name))
            .Select(f => new WebAppEffectiveValue(f.Name, f.Value!, f.Mode != WebAppFieldMode.Ask, null, []))
            .Concat(open.Values.Select(v => new WebAppEffectiveValue(v.Key, v.Value.Value, v.Value.Locked, NameOf(v.Value.From),
                [.. members.Where(m => m.Kind == v.Value.From.Kind && m.MemberId != v.Value.From.MemberId && m.Values.Any(o => string.Equals(o.Name, v.Key, StringComparison.OrdinalIgnoreCase) && o.Value != v.Value.Value)).Select(NameOf)])));
        return new WebAppEffective
        {
            Allowed = members.Count > 0,
            Through = [.. members.Select(m => names[(m.MemberKind, m.MemberId)])],
            Printers = members.Count == 0 ? [] : [.. open.Printers.Where(p => access.HasPrinterGroup(p.GroupId, PrinterRight.See)).Select(p => new NamedRef(p.Id, p.Name))],
            Values = members.Count == 0 ? [] : [.. values.OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase)],
        };

        string NameOf(MemberRow m) => names[(m.MemberKind, m.MemberId)].Name ?? "";
    }

    // ---- Ändern ----

    public async Task<WebAppDetail> CreateAsync(IAccess access, WebAppInput input, CancellationToken ct = default, Func<DbTx, string, Task>? also = null)
    {
        access.Require(Permissions.WebAppsManage);
        var app = Apply(new AppRow { Id = Ids.New(), Draft = SetzereiJson.Write(new WebAppDefinition()) }, input);
        await checks.RequireShareableAsync(access, [], app.DraftDefinition, [], ct);
        await db.WriteAsync(async tx =>
        {
            await InsertAsync(tx, access, app);
            await RecordAsync(tx, access, "webApp.created", app, new AuditChanges().Add("name", null, app.Name).Add("draft", null, app.DraftDefinition), "created");
            if (also is not null) await also(tx, app.Id);
        }, ct);
        return await GetAsync(access, app.Id, ct);
    }

    /// <summary>Kopie einer Anwendung samt Berechtigten, als neuer Entwurf.</summary>
    public async Task<WebAppDetail> DuplicateAsync(IAccess access, string id, string? name, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        var newId = Ids.New();
        await db.WriteAsync(async tx =>
        {
            var old = await AppRow.LoadAsync(tx, id);
            var copy = Apply(new AppRow { Id = newId, Draft = old.Draft, Description = old.Description }, new WebAppInput { Name = name ?? "" });
            await InsertAsync(tx, access, copy);
            await tx.ExecuteAsync(
                "INSERT INTO webapps_members (app_id, kind, member_id, position, printer_ids, field_values) SELECT @newId, kind, member_id, position, printer_ids, field_values FROM webapps_members WHERE app_id = @id", new { newId, id });
            await RecordAsync(tx, access, "webApp.created", copy, new AuditChanges().Add("name", null, copy.Name), "created", new { copyOf = old.Name });
        }, ct);
        return await GetAsync(access, newId, ct);
    }

    public async Task<WebAppDetail> UpdateAsync(IAccess access, string id, WebAppInput input, int version, CancellationToken ct = default, Func<DbTx, string, Task>? also = null)
    {
        access.Require(Permissions.WebAppsManage);
        var (before, members) = await db.ReadAsync(async r => (await AppRow.LoadAsync(r, id, version), await MembersAsync(r, id)), ct);
        var app = Apply(before, input);
        // Auch was schon veröffentlicht ist, war einmal erlaubt: Den letzten Stand wiederherstellen darf jeder Verwalter.
        if (input.Draft.HasValue) await checks.RequireShareableAsync(access, Known(before), app.DraftDefinition, [.. members.Select(m => m.Values)], ct);
        await db.WriteAsync(async tx =>
        {
            var old = await AppRow.LoadAsync(tx, id, version);
            if (NameKey.Of(app.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, app);
            var changes = new AuditChanges().Add("name", old.Name, app.Name).Add("description", old.Description, app.Description);
            Difference(changes, old.DraftDefinition, app.DraftDefinition);
            if (changes.Any)
            {
                await tx.ExecuteOneAsync("UPDATE webapps_apps SET name = @Name, name_key = @nameKey, description = @Description, draft = @Draft, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version",
                    new { app.Id, app.Name, nameKey = NameKey.Of(app.Name), app.Description, app.Draft, now = clock.UnixMs, by = By(access), old.Version });
                await RecordAsync(tx, access, "webApp.updated", app, changes, "updated");
            }
            if (also is not null) await also(tx, id);
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Entwurf und veröffentlichter Stand: Beides ist schon freigegeben, aber nur so, wie es dort steht.</summary>
    private static IReadOnlyList<WebAppDefinition> Known(AppRow app) => app.PublishedDefinition is { } live ? [app.DraftDefinition, live] : [app.DraftDefinition];

    /// <summary>Werte einer Spalte, die mehrmals mit verschiedenem Inhalt vorkommen.</summary>
    public Task<WebAppDataCheck> CheckDataAsync(IAccess access, WebAppDataSource input, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        return checks.DuplicatesAsync(access, input, ct);
    }

    /// <summary>Macht den Entwurf wirksam. Fehler im Entwurf verhindern das, Warnungen nicht.</summary>
    public async Task<WebAppDetail> PublishAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        var current = await db.ReadAsync(r => AppRow.LoadAsync(r, id, version), ct);
        var draft = current.DraftDefinition;
        var references = await checks.ReferencesAsync(access, draft, [], ct);
        var errors = WebAppChecks.Hints(draft, references, new WebAppVariables([], 0, [], false)).Where(h => h.Severity == "error").ToList();
        if (errors.Count > 0)
        {
            var validation = new Validation();
            foreach (var hint in errors) validation.Add($"draft.{hint.Field}", hint.Text.Key, [.. (hint.Text.Args ?? new Dictionary<string, object?>()).Select(a => (a.Key, a.Value))]);
            throw validation.ToException();
        }
        var assets = await checks.AssetFoldersAsync(access, draft, ct);
        await db.WriteAsync(async tx =>
        {
            var app = await AppRow.LoadAsync(tx, id, version);
            await tx.ExecuteOneAsync(
                """
                UPDATE webapps_apps SET enabled = 1, published = draft, asset_folders = @assets, published_number = published_number + 1, published_at = @now, published_by = @by, version = version + 1
                WHERE id = @id AND version = @version
                """, new { id, version, assets = JsonList.Of(assets), now = clock.UnixMs, by = By(access) });
            var changes = new AuditChanges().Add("state", app.State, WebAppState.Active);
            Difference(changes, app.PublishedDefinition ?? new WebAppDefinition(), app.DraftDefinition);
            await RecordAsync(tx, access, "webApp.published", app, changes, "published", new { number = app.PublishedNumber + 1 });
            // Wer den Verlauf der Werte abschaltet, soll dafür einen eigenen Eintrag im Systemverlauf hinterlassen.
            if (app.PublishedDefinition?.Options.RecordValues != false && !app.DraftDefinition.Options.RecordValues)
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("webapps", "webApp.valuesOff") { Target = TargetOf(app), Changes = new AuditChanges().Add("recordValues", true, false).Items });
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Zurückziehen und den letzten Stand wieder freischalten. Beides gilt sofort, auch für geöffnete Seiten.</summary>
    public async Task<WebAppDetail> SetEnabledAsync(IAccess access, string id, bool enabled, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        await db.WriteAsync(async tx =>
        {
            var app = await AppRow.LoadAsync(tx, id, version);
            if (app.Published is null) throw WebAppsErrors.NotPublished.With(("name", app.Name));
            if (app.Enabled == enabled) return;
            await tx.ExecuteOneAsync("UPDATE webapps_apps SET enabled = @enabled, version = version + 1 WHERE id = @id AND version = @Version", new { id, enabled, app.Version });
            await RecordAsync(tx, access, enabled ? "webApp.resumed" : "webApp.withdrawn", app, new AuditChanges().Add("state", app.State, enabled ? WebAppState.Active : WebAppState.Withdrawn), enabled ? "published" : "withdrawn");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    public Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        return db.WriteAsync(async tx =>
        {
            var app = await AppRow.LoadAsync(tx, id, version);
            await tx.ExecuteOneAsync("DELETE FROM webapps_apps WHERE id = @id", new { id });
            await RecordAsync(tx, access, "webApp.deleted", app, new AuditChanges().Add("draft", app.DraftDefinition, null), "deleted");
        }, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        return action switch
        {
            "delete" => BulkResult.RunAsync(ids, id => DeleteAsync(access, id, null, ct)),
            "withdraw" or "resume" => BulkResult.RunAsync(ids, id => SetEnabledAsync(access, id, action == "resume", null, ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    // ---- Berechtigte ----

    /// <summary>Setzt alle Berechtigten einer Anwendung. Das gilt sofort, ohne Veröffentlichen.</summary>
    public async Task<WebAppDetail> SetMembersAsync(IAccess access, string id, WebAppMembersInput input, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        var members = Checked(input.Members ?? []);
        var known = await db.ReadAsync(r => MembersAsync(r, id), ct);
        await checks.RequirePrintersAsync(access, members.SelectMany(m => m.PrinterIds).Except(known.SelectMany(m => m.Printers)), "members", ct);
        var configured = input.Notify && await mail.IsConfiguredAsync(ct);
        await db.WriteAsync(async tx =>
        {
            var app = await AppRow.LoadAsync(tx, id, version);
            await ReplaceAsync(tx, access, app, members, input.Confirmed, configured);
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Ersetzt die Berechtigten und meldet, wer dadurch neu Zugang hat.</summary>
    internal async Task ReplaceAsync(DbTx tx, IAccess access, AppRow app, IReadOnlyList<WebAppMember> members, bool confirmed, bool notify)
    {
        await RequireExistingAsync(tx, members);
        var old = await MembersAsync(tx, app.Id);
        WebAppChecks.RequireValuesShareable(access, Known(app), [.. old.Select(m => m.Values)], [.. members.Select(m => m.Values)]);
        var before = await PeopleAsync(tx, old.Select(m => (m.MemberKind, m.MemberId)));
        var after = await PeopleAsync(tx, members.Select(m => (m.Kind, m.Id)));
        after.ExceptWith(before);
        if (after.Count >= ConfirmFrom && !confirmed) throw WebAppsErrors.ConfirmMany.With(("count", after.Count));
        await tx.ExecuteAsync("DELETE FROM webapps_members WHERE app_id = @Id", new { app.Id });
        for (var i = 0; i < members.Count; i++)
        {
            await tx.ExecuteAsync("INSERT INTO webapps_members (app_id, kind, member_id, position, printer_ids, field_values) VALUES (@Id, @kind, @memberId, @i, @printers, @values)",
                new { app.Id, kind = EnumText.Of(members[i].Kind), memberId = members[i].Id, i, printers = JsonList.Of(members[i].PrinterIds), values = SetzereiJson.Write(members[i].Values) });
        }
        var names = await NamesAsync(tx, old.Select(m => (m.MemberKind, m.MemberId)).Concat(members.Select(m => (m.Kind, m.Id))));
        var changes = new AuditChanges().Add("members", old.Select(m => Described(m.MemberKind, m.MemberId, m.Printers, m.Values)), members.Select(m => Described(m.Kind, m.Id, m.PrinterIds, m.Values)));
        if (!changes.Any) return;
        await tx.ExecuteOneAsync("UPDATE webapps_apps SET updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version", new { app.Id, app.Version, now = clock.UnixMs, by = By(access) });
        await RecordAsync(tx, access, "webApp.membersChanged", app, changes, "members", new { newPeople = after.Count });
        if (!notify || app.State != WebAppState.Active) return;
        foreach (var userId in after.Order(StringComparer.Ordinal).Take(MaxMails))
        {
            await mail.EnqueueAsync(tx, new MailMessage
            {
                Kind = "webapps.granted", To = [new MailRecipient { UserId = userId }], SubjectKey = "webapps.mail.granted.subject", BodyKey = "webapps.mail.granted.body",
                Args = new Dictionary<string, object?> { ["name"] = app.Name, ["description"] = app.Description ?? "" }, Link = $"#/drucken/{app.Id}", DeduplicationKey = $"webapps.granted:{app.Id}:{userId}",
            });
        }

        object Described(WebAppMemberKind kind, string memberId, IReadOnlyList<string> printers, IReadOnlyList<WebAppMemberValue> values) =>
            new { kind, name = names.GetValueOrDefault((kind, memberId), memberId), printers = printers.Count == 0 ? null : printers, values = values.Count == 0 ? null : values };
    }

    /// <summary>Anwendungen einer Person oder Gruppe, selbst eingetragen oder über Gruppen und Rollen.</summary>
    public async Task<IReadOnlyList<WebAppAssignment>> AssignmentsAsync(IAccess access, WebAppMemberKind kind, string memberId, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsView);
        var person = kind == WebAppMemberKind.User ? await factory.ForUserAsync(memberId, ct) : null;
        return await db.ReadAsync(async r =>
        {
            var apps = await r.QueryAsync<AppRow>("SELECT a.* FROM webapps_apps a ORDER BY a.name_key, a.id");
            var entries = await r.QueryAsync<MemberRow>("SELECT * FROM webapps_members WHERE member_id {IN ids}",
                new { ids = JsonList.Of(new[] { memberId }.Concat(person?.GroupIds ?? []).Concat(person?.RoleIds ?? [])) });
            var names = await NamesAsync(r, entries.Select(e => (e.MemberKind, e.MemberId)));
            return (IReadOnlyList<WebAppAssignment>)
            [
                .. apps.Select(a => new WebAppAssignment(new NamedRef(a.Id, a.Name), a.State, entries.Any(e => e.AppId == a.Id && e.MemberId == memberId),
                    [.. entries.Where(e => e.AppId == a.Id && e.MemberId != memberId).Select(e => names.GetValueOrDefault((e.MemberKind, e.MemberId), ""))])),
            ];
        }, ct);
    }

    /// <summary>Trägt eine Person oder Gruppe in genau diesen Anwendungen ein; Abweichungen vorhandener Einträge bleiben.</summary>
    public async Task<IReadOnlyList<WebAppAssignment>> AssignAsync(IAccess access, WebAppMemberKind kind, string memberId, WebAppAssignInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        var wanted = WebAppRules.Ids(input.AppIds);
        await db.WriteAsync(async tx =>
        {
            var apps = await tx.QueryAsync<AppRow>("SELECT a.* FROM webapps_apps a ORDER BY a.id");
            var missing = wanted.Except(apps.Select(a => a.Id)).ToList();
            if (missing.Count > 0) throw new Validation().Add("appIds", "common.unknownReference", ("ids", missing)).ToException();
            foreach (var app in apps)
            {
                var members = await MembersAsync(tx, app.Id);
                var direct = members.Any(m => m.MemberKind == kind && m.MemberId == memberId);
                if (direct == wanted.Contains(app.Id)) continue;
                var next = members.Where(m => m.MemberKind != kind || m.MemberId != memberId).Select(Member).ToList();
                if (!direct) next.Add(new WebAppMember { Kind = kind, Id = memberId });
                await ReplaceAsync(tx, access, app, next, input.Confirmed, notify: false);
            }
        }, ct);
        return await AssignmentsAsync(access, kind, memberId, ct);
    }

    internal static WebAppMember Member(MemberRow row) => new() { Kind = row.MemberKind, Id = row.MemberId, PrinterIds = row.Printers, Values = row.Values };

    /// <summary>Einträge in ihrer Reihenfolge.</summary>
    internal static Task<IReadOnlyList<MemberRow>> MembersAsync(DbSession session, string appId) => session.QueryAsync<MemberRow>("SELECT * FROM webapps_members WHERE app_id = @appId ORDER BY position, member_id", new { appId });

    /// <summary>Aktive Personen hinter Einträgen.</summary>
    private static async Task<HashSet<string>> PeopleAsync(DbSession session, IEnumerable<(WebAppMemberKind Kind, string Id)> members)
    {
        var list = members.ToList();
        return (await session.QueryAsync<string>(
            """
            SELECT u.id FROM security_users u WHERE u.status = 'active' AND (u.id {IN users}
                OR EXISTS (SELECT 1 FROM security_group_members gm JOIN security_groups g ON g.id = gm.group_id WHERE gm.user_id = u.id AND g.status = 'active' AND g.id {IN groups})
                OR EXISTS (SELECT 1 FROM security_role_members rm JOIN security_roles r ON r.id = rm.role_id WHERE r.status = 'active' AND r.id {IN roles} AND rm.member_kind = 'user' AND rm.member_id = u.id)
                OR EXISTS (SELECT 1 FROM security_group_members gm JOIN security_groups g ON g.id = gm.group_id JOIN security_role_members rm ON rm.member_kind = 'group' AND rm.member_id = g.id
                    JOIN security_roles r ON r.id = rm.role_id WHERE gm.user_id = u.id AND g.status = 'active' AND r.status = 'active' AND r.id {IN roles}))
            """, new { users = Of(WebAppMemberKind.User), groups = Of(WebAppMemberKind.Group), roles = Of(WebAppMemberKind.Role) })).ToHashSet(StringComparer.Ordinal);

        string Of(WebAppMemberKind kind) => JsonList.Of(list.Where(m => m.Kind == kind).Select(m => m.Id));
    }

    internal static async Task<IReadOnlyDictionary<(WebAppMemberKind Kind, string Id), string>> NamesAsync(DbSession session, IEnumerable<(WebAppMemberKind Kind, string Id)> members)
    {
        var rows = await session.QueryAsync<NameRow>(
            """
            SELECT 'user' AS kind, id, display_name AS name FROM security_users WHERE id {IN ids} UNION ALL SELECT 'group', id, name FROM security_groups WHERE id {IN ids}
            UNION ALL SELECT 'role', id, name FROM security_roles WHERE id {IN ids}
            """, new { ids = JsonList.Of(members.Select(m => m.Id).Distinct(StringComparer.Ordinal)) });
        return rows.ToDictionary(r => (EnumText.Parse<WebAppMemberKind>(r.Kind), r.Id), r => r.Name);
    }

    private static IReadOnlyList<WebAppMember> Checked(IReadOnlyList<WebAppMember> members)
    {
        var v = new Validation();
        if (members.Count > MaxMembers) v.Add("members", "common.tooMany", ("max", MaxMembers)).ThrowIfInvalid();
        var seen = new HashSet<(WebAppMemberKind, string)>();
        var result = new List<WebAppMember>();
        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            if (!seen.Add((member.Kind, member.Id))) continue;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var values = new List<WebAppMemberValue>();
            for (var k = 0; k < (member.Values?.Count ?? 0); k++)
            {
                var value = member.Values![k];
                var name = v.Required($"members[{i}].values[{k}].name", value.Name);
                if (name.Length > 0 && !names.Add(name)) v.Add($"members[{i}].values[{k}].name", "webapps.fieldTwice", ("name", name));
                if (value.Value?.Length > 2000) v.Add($"members[{i}].values[{k}].value", "common.tooLong", ("max", 2000));
                values.Add(new WebAppMemberValue(name, value.Value ?? "", value.Locked));
            }
            result.Add(new WebAppMember { Kind = member.Kind, Id = member.Id, PrinterIds = WebAppRules.Ids(member.PrinterIds), Values = values });
        }
        v.ThrowIfInvalid();
        return result;
    }

    private static async Task RequireExistingAsync(DbSession session, IReadOnlyList<WebAppMember> members)
    {
        await AccountStore.ExistingAsync(session, "security_users", members.Where(m => m.Kind == WebAppMemberKind.User).Select(m => m.Id), "members");
        await AccountStore.ExistingAsync(session, "security_groups", members.Where(m => m.Kind == WebAppMemberKind.Group).Select(m => m.Id), "members");
        await AccountStore.ExistingAsync(session, "security_roles", members.Where(m => m.Kind == WebAppMemberKind.Role).Select(m => m.Id), "members");
    }

    private async Task<IReadOnlyList<WebAppMember>> NamedAsync(IReadOnlyList<MemberRow> members, CancellationToken ct)
    {
        var people = await principals.GetAsync([.. members.Where(m => m.MemberKind != WebAppMemberKind.Role).Select(m => m.MemberId)], ct);
        var roles = await principals.RolesAsync([.. members.Where(m => m.MemberKind == WebAppMemberKind.Role).Select(m => m.MemberId)], ct);
        return
        [
            .. members.Select(m => m.MemberKind == WebAppMemberKind.Role
                ? Member(m) with { Name = roles.GetValueOrDefault(m.MemberId)?.Name, NameKey = roles.GetValueOrDefault(m.MemberId)?.NameKey, Active = roles.ContainsKey(m.MemberId) }
                : Member(m) with { Name = people.GetValueOrDefault(m.MemberId)?.Name, Detail = people.GetValueOrDefault(m.MemberId)?.Detail, Active = people.GetValueOrDefault(m.MemberId)?.Active == true }),
        ];
    }

    // ---- Hilfen ----

    private static AppRow Apply(AppRow old, WebAppInput input)
    {
        var v = new Validation();
        var app = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? v.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? v.Text("description", input.Description.Value, 500, multiline: true) : old.Description,
            Draft = input.Draft is { HasValue: true, Value: { } draft } ? SetzereiJson.Write(WebAppRules.Clean(draft, v, "draft")) : old.Draft,
        };
        v.ThrowIfInvalid();
        return app;
    }

    private async Task InsertAsync(DbTx tx, IAccess access, AppRow app)
    {
        await RequireFreeNameAsync(tx, app);
        await tx.ExecuteAsync(
            """
            INSERT INTO webapps_apps (id, name, name_key, description, enabled, draft, asset_folders, published_number, created_at, created_by, updated_at, updated_by, version)
            VALUES (@Id, @Name, @nameKey, @Description, 0, @Draft, '[]', 0, @now, @by, @now, @by, 1)
            """, new { app.Id, app.Name, nameKey = NameKey.Of(app.Name), app.Description, app.Draft, now = clock.UnixMs, by = By(access) });
    }

    private static async Task RequireFreeNameAsync(DbTx tx, AppRow app)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM webapps_apps WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(app.Name), app.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    /// <summary>Unterschiede je Abschnitt, damit der Verlauf nicht bei jeder Beschriftung die ganze Beschreibung wiederholt.</summary>
    private static void Difference(AuditChanges changes, WebAppDefinition old, WebAppDefinition current) => changes
        .Add("sources", old.Sources, current.Sources).Add("drafts", old.Drafts, current.Drafts).Add("printers", old.Printers, current.Printers).Add("fields", old.Fields, current.Fields)
        .Add("records", old.Records, current.Records).Add("options", old.Options, current.Options).Add("networks", old.Networks, current.Networks);

    private static WebAppItem Item(AppRow app, int members, bool broken) => new()
    {
        Id = app.Id, Name = app.Name, Description = app.Description, State = app.State, Changed = app.Published is not null && app.Published != app.Draft, Members = members, Broken = broken,
        UpdatedAt = app.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(app.UpdatedBy), PublishedAt = app.PublishedAt, PublishedBy = PrincipalRef.FromColumn(app.PublishedBy),
        PublishedNumber = app.PublishedNumber, Version = app.Version,
    };

    private static string By(IAccess access) => access.Actor.ToRef().ToColumn();

    internal static AuditTarget TargetOf(AppRow app) => new("webApp", app.Id, app.Name);

    private async Task RecordAsync(DbTx tx, IAccess access, string action, AppRow app, AuditChanges changes, string change, object? details = null)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("webapps", action) { Target = TargetOf(app), Changes = changes.Items, Details = details });
        events.PublishAfter(tx, WebAppsTopics.Apps, new { id = app.Id, change });
    }

    private sealed class NameRow
    {
        public string Kind { get; set; } = "";
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
