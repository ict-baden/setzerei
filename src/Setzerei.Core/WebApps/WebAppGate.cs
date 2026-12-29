// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.WebApps;

/// <summary>Wert, den ein Berechtigter statt der Anwendung vorgibt.</summary>
internal sealed record MemberValue(string Value, bool Locked, MemberRow From);

/// <summary>Geöffnete Anwendung: alles, was für diese Person an diesem Ort gilt.</summary>
internal sealed record OpenWebApp
{
    public required AppRow App { get; init; }
    public required WebAppDefinition Definition { get; init; }

    /// <summary>
    /// Rechte, mit denen die Anwendung druckt: Handelnder ist die Person, erlaubt ist nur, was die Anwendung freigibt. Deshalb kann jemand über sie
    /// drucken, der in der Ablage nichts sieht, und nichts darüber hinaus.
    /// </summary>
    public required IAccess Access { get; init; }

    /// <summary>Vorlagen, die sich hier drucken lassen, nach Pfad.</summary>
    public required IReadOnlyList<LibraryFileRef> Templates { get; init; }

    /// <summary>Vorlagen der Anwendung, die zurzeit niemand drucken kann: stillgelegt, nicht freigegeben oder zurückgenommen.</summary>
    public required IReadOnlyList<LibraryFileRef> Blocked { get; init; }

    /// <summary>Ordner mit Bildern, Schriften und Daten, die mit der Anwendung freigegeben sind.</summary>
    public required IReadOnlyList<string> AssetFolders { get; init; }

    /// <summary>Die Person selbst, mit ihren eigenen Rechten.</summary>
    public required IAccess Person { get; init; }

    /// <summary>Erlaubte Drucker; bei eigenen Druckern eines Berechtigten in dessen Reihenfolge.</summary>
    public required IReadOnlyList<PrinterInfo> Printers { get; init; }

    /// <summary>Drucker am Arbeitsplatz, der erste zuerst; leer an anderen Geräten.</summary>
    public required IReadOnlyList<string> StationPrinterIds { get; init; }

    public required IReadOnlyDictionary<string, MemberValue> Values { get; init; }

    /// <summary>Name des Arbeitsplatzes.</summary>
    public string? Station { get; init; }

    /// <summary>Diese Vorlage bietet eine Anwendung an: in Gebrauch und veröffentlicht, mit Entwürfen auch ohne.</summary>
    public static bool IsOffered(WebAppDefinition definition, LibraryFileRef template) => !template.Retired && (definition.Drafts || template.PublishedRevision is not null);

    /// <summary>Gewünschte Revision einer Vorlage.</summary>
    public string? Revision => Definition.Drafts ? "latest" : null;

    public PrinterInfo? Printer(string id) => Printers.FirstOrDefault(p => p.Id == id);
}

/// <summary>Prüft, ob und womit jemand eine Anwendung benutzen darf, und baut die Rechte für ihre Druckaufträge.</summary>
internal sealed class WebAppGate(Db db, RightsLoader loader, IAccessFactory factory, LibraryService library, ITemplateGuard guard, IAuditLog audit, Clock clock, IPrinterDirectory? directory = null)
{
    /// <summary>So lange gilt, aus welchen Ordnern eine Fassung Bilder und Daten holt; verschobene Dateien wirken danach.</summary>
    private static readonly TimeSpan AssetAge = TimeSpan.FromMinutes(1);

    /// <summary>Ordner, aus denen eine Fassung Bilder und Daten holt, und wer sie geschrieben hat.</summary>
    private sealed record Needs(IReadOnlyList<string> Folders, PrincipalRef? Author);

    private readonly ByteCache<Needs> _assetFolders = new(1024 * 1024);

    private const string MemberOf = "((m.kind = 'user' AND m.member_id = @me) OR (m.kind = 'group' AND m.member_id {IN groups}) OR (m.kind = 'role' AND m.member_id {IN roles}))";

    /// <summary>Veröffentlichte Anwendungen, die der Handelnde hier benutzen darf, nach Name.</summary>
    public async Task<IReadOnlyList<AppRow>> ListAsync(IAccess access, SessionLimit? limit, CancellationToken ct)
    {
        if (access.Actor.UserId is null) return [];
        var (rows, station) = await db.ReadAsync(async r => (
            await r.QueryAsync<AppRow>($"SELECT a.* FROM webapps_apps a WHERE a.enabled = 1 AND a.published IS NOT NULL AND EXISTS (SELECT 1 FROM webapps_members m WHERE m.app_id = a.id AND {MemberOf}) ORDER BY a.name_key, a.id", Me(access)),
            await StationAsync(r, limit)), ct);
        return [.. rows.Where(a => InReach(a.Id, limit, station) && Security.Networks.Allows(a.PublishedDefinition?.Networks ?? [], access.Actor.Address))];
    }

    /// <summary>Veröffentlichte Anwendung, für die der Handelnde berechtigt ist; Netze prüft erst das Öffnen.</summary>
    public Task<AppRow?> FindAsync(IAccess access, string id, CancellationToken ct) => db.ReadAsync(async r =>
        await r.FirstAsync<AppRow>("SELECT * FROM webapps_apps WHERE id = @id AND enabled = 1 AND published IS NOT NULL", new { id }) is { } app && (await MembersAsync(r, access, id)).Count > 0 ? app : null, ct);

    /// <summary>Öffnet eine Anwendung oder nennt den Grund, warum das nicht geht. Wer nicht berechtigt ist, erfährt nicht, dass es sie gibt.</summary>
    public async Task<OpenWebApp> OpenAsync(IAccess access, string id, SessionLimit? limit, CancellationToken ct)
    {
        if (access.Actor.UserId is null || !Ids.IsValid(id)) throw CommonErrors.NotFound.Error();
        var (app, members, station) = await db.ReadAsync(async r => (
            await r.FirstAsync<AppRow>("SELECT * FROM webapps_apps WHERE id = @id", new { id }),
            await MembersAsync(r, access, id),
            await StationAsync(r, limit)), ct);
        if (app is null || members.Count == 0 || !InReach(id, limit, station)) throw CommonErrors.NotFound.Error();
        if (app.State != WebAppState.Active || app.PublishedDefinition is not { } definition) throw WebAppsErrors.NotPublished.With(("name", app.Name));
        if (!Security.Networks.Allows(definition.Networks ?? [], access.Actor.Address)) throw WebAppsErrors.NetworkDenied.With(("name", app.Name));
        return await BuildAsync(access, app, definition, SetzereiJson.ReadList(app.AssetFolders), members, station, ct);
    }

    /// <summary>Was für diese Person gälte, für die Ansicht des Verwalters: mit dem Entwurf, ohne Netze und Arbeitsplatz.</summary>
    public async Task<OpenWebApp> TryAsync(IAccess person, AppRow app, IReadOnlyList<MemberRow> members, CancellationToken ct) =>
        await BuildAsync(person, app, app.DraftDefinition, [], members, null, ct);

    /// <summary>Einträge, die auf den Handelnden zutreffen, der stärkste zuerst.</summary>
    public static async Task<IReadOnlyList<MemberRow>> MembersAsync(DbSession session, IAccess access, string appId) => MemberRow.Ranked(
        await session.QueryAsync<MemberRow>($"SELECT m.* FROM webapps_members m WHERE m.app_id = @appId AND {MemberOf}",
            new { appId, me = access.Actor.UserId ?? "", groups = JsonList.Of(access.GroupIds), roles = JsonList.Of(access.RoleIds) }));

    /// <summary>Alle Drucker einer Beschreibung bzw. einer eigenen Liste, ohne Rechteprüfung; ausgeschaltete fehlen.</summary>
    public async Task<IReadOnlyList<PrinterInfo>> PrintersAsync(IReadOnlyCollection<string> ids, IReadOnlyCollection<string> groupIds, CancellationToken ct)
    {
        if (directory is null || (ids.Count == 0 && groupIds.Count == 0)) return [];
        var all = await directory.ListAsync(factory.System(), PrinterRight.Print, ct);
        var tree = groupIds.Count == 0 ? Hierarchy.Empty : await db.ReadAsync(async r => await loader.TreeAsync(r, HierarchyKind.PrinterGroup, (await loader.VersionAsync(r)).PrinterGroups), ct);
        var named = ids.Select(id => all.FirstOrDefault(p => p.Id == id)).OfType<PrinterInfo>();
        var grouped = all.Where(p => p.GroupId is { } group && tree.PathUp(group).Any(n => groupIds.Contains(n.Id))).OrderBy(p => NameKey.Of(p.Name), StringComparer.Ordinal);
        return [.. named.Concat(grouped).DistinctBy(p => p.Id)];
    }

    /// <summary>Druckergruppen mit Namen; gelöschte fehlen.</summary>
    public async Task<IReadOnlyList<HierarchyNode>> PrinterGroupsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var tree = await db.ReadAsync(async r => await loader.TreeAsync(r, HierarchyKind.PrinterGroup, (await loader.VersionAsync(r)).PrinterGroups), ct);
        return [.. ids.Select(tree.Find).OfType<HierarchyNode>()];
    }

    private async Task<OpenWebApp> BuildAsync(IAccess access, AppRow app, WebAppDefinition definition, IReadOnlyList<string> assetFolders, IReadOnlyList<MemberRow> members, StationRow? station, CancellationToken ct)
    {
        var templates = await library.InPlacesAsync([.. definition.Sources.Where(s => s.Kind == WebAppSourceKind.File).Select(s => s.Id)],
            [.. definition.Sources.Where(s => s.Kind == WebAppSourceKind.Folder).Select(s => (s.Id, s.Subfolders))], ct);
        var offered = templates.Where(t => OpenWebApp.IsOffered(definition, t)).ToList();
        var stationPrinters = station is null ? [] : SetzereiJson.ReadList(station.PrinterIds);
        var printers = await AllowedAsync(access, definition.Printers, members, stationPrinters, ct);
        return new OpenWebApp
        {
            App = app,
            Definition = definition,
            Templates = offered,
            Blocked = [.. templates.Except(offered)],
            AssetFolders = assetFolders,
            Person = access,
            Printers = printers,
            StationPrinterIds = stationPrinters,
            Values = Merge(members),
            Station = station?.Name,
            Access = await RightsAsync(access, app, definition, FoldersOf(offered), assetFolders, printers, ct),
        };
    }

    private static IReadOnlyList<string?> FoldersOf(IEnumerable<LibraryFileRef> templates) => [.. templates.Select(t => t.FolderId).Distinct()];

    /// <summary>
    /// Vorlage der Anwendung oder der Grund, warum sie sich gerade nicht drucken lässt. Zu einer Vorlage, die nicht zur Anwendung gehört, kommt 404: Ob
    /// es sie gibt, geht den Aufrufer nichts an.
    /// </summary>
    public async Task<LibraryFileRef> TemplateAsync(OpenWebApp app, string id, CancellationToken ct)
    {
        if (app.Templates.FirstOrDefault(t => t.Id == id) is { } template) return template;
        if (app.Blocked.All(t => t.Id != id)) throw CommonErrors.NotFound.Error();
        throw await library.ProblemAsync(id, ct) ?? WebAppsErrors.NotOffered.Error(); // inzwischen freigegeben: beim nächsten Öffnen dabei
    }

    /// <summary>
    /// Nimmt die Ordner dazu, aus denen die heutige Fassung einer Vorlage Bilder und Daten holt. Beim Veröffentlichen der Anwendung gab es diese Fassung
    /// vielleicht noch nicht. Es bleibt bei derselben Grenze: nur Ordner, die der Veröffentlichende lesen darf. Ihn hat aber niemand gefragt, deshalb muss
    /// auch der Verfasser der Fassung sie lesen dürfen: Sonst holte sich, wer die Vorlage ändern darf, mit fremden Rechten Dateien. Was so nicht dazukommt,
    /// gibt erst ein erneutes Veröffentlichen frei. Was dazukommt, bleibt bis dahin: Sonst druckte die Anwendung nicht mehr, sobald einer der beiden geht.
    /// </summary>
    public async Task<OpenWebApp> WithAssetsAsync(OpenWebApp app, LibraryFileRef template, CancellationToken ct)
    {
        var key = $"{template.Id} {(app.Definition.Drafts ? template.Revision : template.PublishedRevision)}";
        if (_assetFolders.Get(key, clock.Now) is not { } needs)
        {
            needs = await NeedsAsync(template.Id, app.Revision, ct);
            _assetFolders.Set(key, needs, 300 + (needs.Folders.Count * 60), clock.Now + AssetAge);
        }
        var missing = needs.Folders.Where(id => !app.Access.HasFolder(id, FolderRight.Read) && !app.Access.HasFolder(id, FolderRight.Print)).ToList();
        if (missing.Count == 0 || PrincipalRef.FromColumn(app.App.PublishedBy) is not { } publisher) return app;
        var (publishing, writing) = await db.ReadAsync(async r => (await factory.ForAsync(r, publisher), await AuthorRightsAsync(r, needs.Author)), ct);
        missing.RemoveAll(id => publishing?.HasFolder(id, FolderRight.Read) != true || writing?.HasFolder(id, FolderRight.Read) != true);
        if (missing.Count == 0) return app;
        IReadOnlyList<string> folders = [.. app.AssetFolders, .. missing];
        await KeepAsync(app.App, template, folders, missing, ct);
        return app with { AssetFolders = folders, Access = await RightsAsync(app.Person, app.App, app.Definition, FoldersOf(app.Templates), folders, app.Printers, ct) };
    }

    /// <summary>Merkt sich dazugekommene Ordner, solange niemand die Anwendung inzwischen neu veröffentlicht hat.</summary>
    private async Task KeepAsync(AppRow app, LibraryFileRef template, IReadOnlyList<string> folders, IReadOnlyList<string> added, CancellationToken ct)
    {
        var names = await library.FolderPathsAsync(added, ct);
        await db.WriteAsync(async tx =>
        {
            var changed = await tx.ExecuteAsync("UPDATE webapps_apps SET asset_folders = @folders WHERE id = @Id AND asset_folders = @AssetFolders AND published_number = @PublishedNumber",
                new { folders = JsonList.Of(folders), app.Id, app.AssetFolders, app.PublishedNumber });
            if (changed == 0) return;
            await audit.AppendAsync(tx, Actor.System(), new AuditEntry("webapps", "webApp.assetsAdded")
            {
                Target = WebAppService.TargetOf(app), Details = new { template = template.Path, folders = added.Select(id => names.GetValueOrDefault(id, id)) },
            });
        }, ct);
    }

    /// <summary>
    /// Ordner mit Bildern, Schriften und Daten einer Vorlage und darunter die, die der Verfasser ihrer Fassung nicht lesen darf: Dass die Vorlage auf sie
    /// verweist, sagt dann nichts darüber, ob er das durfte.
    /// </summary>
    public async Task<(IReadOnlyList<string> Folders, IReadOnlyList<string> Unvouched)> AssetsAsync(string templateId, string? revision, CancellationToken ct)
    {
        var needs = await NeedsAsync(templateId, revision, ct);
        if (needs.Folders.Count == 0) return ([], []);
        var writing = await db.ReadAsync(r => AuthorRightsAsync(r, needs.Author), ct);
        return (needs.Folders, [.. needs.Folders.Where(id => writing?.HasFolder(id, FolderRight.Read) != true)]);
    }

    private async Task<Needs> NeedsAsync(string templateId, string? revision, CancellationToken ct)
    {
        var file = await library.GetForPrintAsync(factory.System(), templateId, revision, TemplateUse.Preview, ct);
        var targets = (await guard.InspectAsync(file.Content, file.File.FolderId, ct)).Dependencies.Select(d => d.TargetId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (targets.Count == 0) return new Needs([], null);
        return new Needs([.. (await library.GetAsync(targets, ct)).Values.Select(f => f.FolderId).OfType<string>().Distinct(StringComparer.Ordinal)], await library.AuthorAsync(file.RevisionId, ct));
    }

    /// <summary>Rechte des Verfassers. Was der Server selbst schrieb, etwa beim Abgleich, stammt von jemandem, der hier keine Rechte hat.</summary>
    private async Task<IAccess?> AuthorRightsAsync(DbSession session, PrincipalRef? author) => author is null or { Kind: ActorKind.System } ? null : await factory.ForAsync(session, author);

    /// <summary>Am Arbeitsplatz dessen Drucker, sonst die eigenen des stärksten Eintrags, sonst die der Anwendung.</summary>
    private async Task<IReadOnlyList<PrinterInfo>> AllowedAsync(IAccess access, WebAppPrinters printers, IReadOnlyList<MemberRow> members, IReadOnlyList<string> stationPrinters, CancellationToken ct)
    {
        if (printers.Mode == WebAppPrinterMode.Station && stationPrinters.Count > 0) return await PrintersAsync(stationPrinters, [], ct);
        if (members.Select(m => m.Printers).FirstOrDefault(p => p.Count > 0) is { } own) return await PrintersAsync(own, [], ct);
        if (printers.Mode != WebAppPrinterMode.Own) return await PrintersAsync(printers.PrinterIds, printers.GroupIds, ct);
        // Eine beschränkte Sitzung trägt keine Rechte; hier zählen die der Person.
        var person = access.Actor.UserId is { } id ? await factory.ForUserAsync(id, ct) : null;
        return directory is null || person is null ? [] : [.. (await directory.ListAsync(person, PrinterRight.Print, ct)).OrderBy(p => NameKey.Of(p.Name), StringComparer.Ordinal)];
    }

    /// <summary>Je Variable gilt der stärkste Eintrag; Einträge ohne diese Variable ändern nichts.</summary>
    public static IReadOnlyDictionary<string, MemberValue> Merge(IReadOnlyList<MemberRow> ranked)
    {
        var values = new Dictionary<string, MemberValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in ranked)
        {
            foreach (var value in member.Values) values.TryAdd(value.Name, new MemberValue(value.Value, value.Locked, member));
        }
        return values;
    }

    private async Task<Access> RightsAsync(IAccess access, AppRow app, WebAppDefinition definition, IReadOnlyCollection<string?> folders, IReadOnlyCollection<string> assetFolders, IReadOnlyList<PrinterInfo> printers, CancellationToken ct)
    {
        var (folderTree, printerTree, members) = await db.ReadAsync(async r =>
        {
            var version = await loader.VersionAsync(r);
            var memberIds = printers.SelectMany(p => p.MemberIds).Distinct(StringComparer.Ordinal).ToList();
            return (await loader.TreeAsync(r, HierarchyKind.Folder, version.Folders), await loader.TreeAsync(r, HierarchyKind.PrinterGroup, version.PrinterGroups),
                memberIds.Count == 0 || directory is null ? [] : (await directory.GetAsync(r, memberIds)).Values.ToList());
        }, ct);
        var print = RightsCatalog.Mask(definition.Drafts ? [FolderRight.Print, FolderRight.ReadDrafts] : [FolderRight.Print, FolderRight.Read]);
        var assets = RightsCatalog.Mask([FolderRight.Read]);
        var groups = printers.Concat(members).Select(p => p.GroupId).ToHashSet();
        var use = RightsCatalog.Mask([PrinterRight.Print]);
        var permissions = new HashSet<string>(StringComparer.Ordinal) { Permissions.PrintSubmit };
        if (definition.Options.Reprint) permissions.UnionWith([Permissions.HistoryViewOwn, Permissions.HistoryReprint]);
        var role = new RoleRights($"webapp:{app.Id}", app.Name, false, permissions,
            Exactly(folderTree, id => folders.Contains(id) ? print : id is not null && assetFolders.Contains(id) ? assets : 0),
            Exactly(printerTree, id => groups.Contains(id) ? use : 0));
        return new Access(access.Actor, new EffectiveRights([role], access.GroupIds, folderTree, printerTree));
    }

    /// <summary>Rechte genau an den genannten Knoten: Was sonst nach unten vererbt würde, wird dort ausdrücklich genommen.</summary>
    private static TreeRights Exactly(Hierarchy tree, Func<string?, int> mask) =>
        new(mask(null), tree.Nodes.Where(n => mask(n.Id) != mask(n.ParentId)).ToDictionary(n => n.Id, n => mask(n.Id), StringComparer.Ordinal));

    private static object Me(IAccess access) => new { me = access.Actor.UserId ?? "", groups = JsonList.Of(access.GroupIds), roles = JsonList.Of(access.RoleIds) };

    /// <summary>Eine Sitzung für eine einzelne Anwendung oder einen Arbeitsplatz reicht nur so weit.</summary>
    private static bool InReach(string appId, SessionLimit? limit, StationRow? station) =>
        (limit?.TargetId is not { } target || target == appId) && (station?.AppIds is not { } apps || SetzereiJson.ReadList(apps).Contains(appId));

    private static async Task<StationRow?> StationAsync(DbSession session, SessionLimit? limit) => limit?.DeviceId is not { } id ? null
        : await session.FirstAsync<StationRow>("SELECT * FROM webapps_stations WHERE id = @id AND enabled = 1", new { id }) ?? throw SecurityErrors.SignInRequired.Error();
}
