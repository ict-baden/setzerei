// SPDX-License-Identifier: MIT
using Plakette.Core.Devices;
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>
/// Drucker verwalten. Wer <see cref="PrinterRight.Manage"/> an der Gruppe hat, ändert Einstellungen; Anlegen, Löschen und alles, was die
/// Verbindung oder das Gerät betrifft, verlangt zusätzlich <see cref="Permissions.PrintersManage"/>, das Verschieben in eine andere Gruppe
/// <see cref="Permissions.PrintersManageGroups"/>.
/// </summary>
internal sealed class PrinterService(
    Db db, PrinterStore store, PrinterStatusService status, IStamps stamps, IAuditLog audit, IEventHub events, ISettings settings, SetzereiOptions options, Clock clock) : IPrinterControl
{
    private const int MaxTags = 20;
    private const int MaxTagLength = 40;
    private const int MaxMembers = 50;

    /// <summary>Stand des Verzeichnisses; als Erstes in jeder Änderung erhöht, damit Umleitungen und Verbünde sich nicht gegenseitig überholen.</summary>
    internal const string DirectoryStamp = "printers.directory";

    private const string ListColumns = $"""
        p.*, g.name AS group_name, t.name AS redirect_name, t.group_id AS redirect_group_id, (SELECT COUNT(*) FROM printer_members m WHERE m.pool_id = p.id) AS member_count,
        k.name AS computer_name, k.group_id AS computer_group_id, o.id AS site_id, o.name AS site_name,
        s.health, s.reasons, s.detail, s.origin, s.since, s.checked_at, COALESCE(s.next_check_at, 0) AS next_check_at
        """;

    private const string ListTables = """
        printers p LEFT JOIN printer_groups g ON g.id = p.group_id LEFT JOIN printers t ON t.id = p.redirect_to_id LEFT JOIN printer_status s ON s.printer_id = p.id
        LEFT JOIN computers k ON k.id = p.computer_id LEFT JOIN sites o ON o.id = k.site_id
        """;

    /// <summary>Störungen zuerst, dann nach Name; stillgelegte am Ende.</summary>
    private const string Attention =
        $"CASE WHEN p.enabled = 0 THEN '9' ELSE CASE {StatusLimits.HealthSql} WHEN 'error' THEN '1' WHEN 'offline' THEN '2' WHEN 'warning' THEN '3' WHEN 'unknown' THEN '5' ELSE '6' END END || p.name_key";

    private static readonly ListDefinition Printers = new ListDefinition(ListColumns, ListTables, "p.id")
        .Text("name", "p.name", "p.name_key").Text("description", "p.description").Text("location", "p.location").Text("address", "p.address").Text("manufacturer", "p.manufacturer").Text("model", "p.model")
        .Text("groupName", "g.name", "g.name_key").Text("attention", "p.name", Attention)
        .Token("health", StatusLimits.HealthSql).Token("connection", "p.connection").Token("language", "p.language").Token("groupId", "p.group_id", sortable: false).Token("settingsSource", "p.settings_source")
        .Token("printProfileId", "p.print_profile_id", sortable: false).Token("computerId", "p.computer_id", sortable: false).Token("siteId", "k.site_id", sortable: false).Number("dpi", "p.dpi").Flag("enabled", "p.enabled").Flag("held", "p.held").Flag("blockedForAutomation", "p.blocked_automation")
        .Flag("redirected", "(CASE WHEN p.redirect_to_id IS NULL THEN 0 ELSE 1 END)").Related("tag", "EXISTS (SELECT 1 FROM printer_tags x WHERE x.printer_id = p.id AND x.tag_key {0})")
        .Time("createdAt", "p.created_at").Time("checkedAt", "s.checked_at", nullable: true)
        .Search("p.name", "COALESCE(p.description, '')", "COALESCE(p.location, '')", "p.address", "COALESCE(p.manufacturer, '')", "COALESCE(p.model, '')").DefaultSort("name");

    /// <summary>Sichtbare Drucker. <paramref name="group"/>: Gruppe samt Untergruppen, <c>none</c> = ohne Gruppe.</summary>
    public async Task<Page<PrinterItem>> ListAsync(IAccess access, ListQuery query, string? group = null, CancellationToken ct = default)
    {
        var limits = await status.LimitsAsync(ct);
        return await db.ReadAsync(async r =>
        {
            var (where, args) = await WhereAsync(r, access, group, limits);
            var page = await Printers.PageAsync<PrinterRow>(r, FoldTags(query), where, args);
            var tags = await TagsOfAsync(r, page.Items.Select(p => p.Id));
            return page.Select(p => Item(p, access, limits, tags));
        }, ct);
    }

    /// <summary>Drucker für den Export, höchstens <paramref name="max"/>.</summary>
    public async Task<IReadOnlyList<PrinterDetail>> ExportAsync(IAccess access, ListQuery query, string? group, int max, CancellationToken ct = default)
    {
        var limits = await status.LimitsAsync(ct);
        return await db.SnapshotAsync(async r =>
        {
            var (where, args) = await WhereAsync(r, access, group, limits);
            var items = new List<PrinterDetail>();
            var ids = new List<string>();
            await foreach (var row in Printers.StreamAsync<PrinterRow>(r, FoldTags(query), where, args, max)) ids.Add(row.Id);
            foreach (var id in ids) items.Add(await DetailAsync(r, access, id, limits));
            return items;
        }, ct);
    }

    public async Task<PrinterDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        var limits = await status.LimitsAsync(ct);
        return await db.ReadAsync(async r =>
        {
            var printer = await DetailAsync(r, access, id, limits);
            access.RequirePrinterGroup(printer.Group?.Id, PrinterRight.See);
            return printer;
        }, ct);
    }

    /// <summary>Zahl der sichtbaren Drucker je Zustand.</summary>
    public async Task<PrinterCounts> SummaryAsync(IAccess access, CancellationToken ct = default) => Count((await CountRowsAsync(access, ct)).ToList());

    /// <summary>Schlagwörter der sichtbaren Drucker mit ihrer Häufigkeit.</summary>
    public async Task<IReadOnlyList<TagCount>> TagsAsync(IAccess access, CancellationToken ct = default)
    {
        var (condition, groups) = access.PrinterGroups(PrinterRight.See).Sql("p.group_id", "groups");
        return await db.ReadAsync(r => r.QueryAsync<TagCount>(
            $"SELECT MIN(x.tag) AS tag, COUNT(*) AS count FROM printer_tags x JOIN printers p ON p.id = x.printer_id WHERE {condition} GROUP BY x.tag_key ORDER BY x.tag_key LIMIT 1000", new { groups }), ct);
    }

    /// <summary>Wechsel des Zustands, der neueste zuerst.</summary>
    public async Task<Page<PrinterStatusChange>> HistoryAsync(IAccess access, string id, ListQuery query, CancellationToken ct = default) => await db.ReadAsync(async r =>
    {
        var printer = await PrinterStore.FindAsync(r, id) ?? throw CommonErrors.NotFound.Error();
        access.RequirePrinterGroup(printer.GroupId, PrinterRight.See);
        var page = await Changes.PageAsync<ChangeRow>(r, query, "c.printer_id = @printer", new { printer = id });
        return page.Select(c => new PrinterStatusChange
        {
            Id = c.Id, At = c.At, From = EnumText.Parse<PrinterHealth>(c.FromHealth), To = EnumText.Parse<PrinterHealth>(c.ToHealth), Reasons = SetzereiJson.ReadList(c.Reasons), Detail = c.Detail,
            Origin = EnumText.TryParse<PrinterStatusOrigin>(c.Origin, out var origin) ? origin : null,
        });
    }, ct);

    private static readonly ListDefinition Changes = new ListDefinition("c.*", "printer_status_changes c", "c.id").Time("at", "c.at").Token("to", "c.to_health").DefaultSort("-at");

    public async Task<PrinterDetail> CreateAsync(IAccess access, PrinterInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManage);
        var limits = await status.LimitsAsync(ct);
        return await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, DirectoryStamp);
            var printer = await ApplyAsync(tx, access, null, input);
            var by = access.Actor.ToRef().ToColumn();
            await tx.ExecuteAsync(
                """
                INSERT INTO printers (id, name, name_key, description, location, group_id, computer_id, connection, address, address_key, certificate_sha256, language, device_profile, manufacturer, model, dpi, heads,
                    head_width_mm, fonts, enabled, held, blocked_automation, group_mode, settings_source, settings, print_profile_id, loaded_media, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Location, @GroupId, @ComputerId, @Connection, @Address, @AddressKey, @CertificateSha256, @Language, @DeviceProfile, @Manufacturer, @Model, @Dpi, @Heads,
                    @HeadWidthMm, @Fonts, @Enabled, 0, 0, @GroupMode, @SettingsSource, @Settings, @PrintProfileId, @LoadedMedia, @now, @by, @now, @by, 1)
                """, Values(printer, by));
            var changes = new AuditChanges();
            await RelationsAsync(tx, access, printer, input, changes);
            await DescribeAsync(tx, new PrinterRow { Enabled = false, Heads = 0, GroupMode = "", SettingsSource = "", Language = "", Connection = "" }, printer, changes);
            await status.ResetAsync(tx, printer.Id, forget: true);
            if (printer.Way == PrinterConnection.Group) await status.RefreshPoolAsync(tx, printer.Id);
            await RecordAsync(tx, access, "printer.created", printer, changes, "created");
            return await DetailAsync(tx, access, printer.Id, limits);
        }, ct);
    }

    public async Task<PrinterDetail> UpdateAsync(IAccess access, string id, PrinterInput input, int version, CancellationToken ct = default)
    {
        var limits = await status.LimitsAsync(ct);
        return await db.WriteAsync(async tx =>
        {
            await UpdateCoreAsync(tx, access, id, input, version);
            return await DetailAsync(tx, access, id, limits);
        }, ct);
    }

    public Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default) => DeleteCoreAsync(access, id, version, ct);

    /// <summary>Warteschlange anhalten, fortsetzen, umleiten, für Automatik sperren.</summary>
    public async Task<PrinterDetail> ControlAsync(IAccess access, string id, PrinterControl input, CancellationToken ct = default)
    {
        var limits = await status.LimitsAsync(ct);
        return await db.WriteAsync(async tx =>
        {
            await ControlCoreAsync(tx, access, id, input);
            return await DetailAsync(tx, access, id, limits);
        }, ct);
    }

    /// <inheritdoc/>
    public Task SetHeldAsync(IAccess access, string printerId, bool held, string? reason = null, CancellationToken ct = default) =>
        db.WriteAsync(tx => ControlCoreAsync(tx, access, printerId, new PrinterControl { Action = held ? PrinterControlAction.Hold : PrinterControlAction.Resume, Reason = reason }), ct);

    /// <summary>Fragt den Zustand sofort ab.</summary>
    public async Task<PrinterDetail> CheckAsync(IAccess access, string id, CancellationToken ct = default)
    {
        await CheckCoreAsync(access, id, ct);
        return await GetAsync(access, id, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, PrinterBulk input, CancellationToken ct = default)
    {
        var tags = Tags(input.Tags, new Validation());
        Func<string, Task> action = input.Action switch
        {
            "hold" => id => Control(id, PrinterControlAction.Hold),
            "resume" => id => Control(id, PrinterControlAction.Resume),
            "blockAutomation" => id => Control(id, PrinterControlAction.BlockAutomation),
            "allowAutomation" => id => Control(id, PrinterControlAction.AllowAutomation),
            "enable" or "disable" => id => Update(id, _ => new PrinterInput { Enabled = input.Action == "enable" }),
            "move" => id => Update(id, _ => new PrinterInput { GroupId = input.GroupId }),
            "assignProfile" => id => Update(id, _ => input.PrintProfileId is null
                ? new PrinterInput { SettingsSource = PrinterSettingsSource.Label }
                : new PrinterInput { SettingsSource = PrinterSettingsSource.Profile, PrintProfileId = input.PrintProfileId }),
            "addTags" => id => Update(id, current => new PrinterInput { Tags = new Optional<IReadOnlyList<string>>([.. current, .. tags], true) }),
            "removeTags" => id => Update(id, current => new PrinterInput
            {
                Tags = new Optional<IReadOnlyList<string>>([.. current.Where(t => !tags.Contains(t, TagComparer.Instance))], true),
            }),
            "check" => id => CheckCoreAsync(access, id, ct),
            "delete" => id => DeleteCoreAsync(access, id, null, ct),
            _ => throw BulkInput.UnknownAction(),
        };
        return BulkResult.RunAsync(input.Ids ?? [], action);

        Task Control(string id, PrinterControlAction control) => db.WriteAsync(tx => ControlCoreAsync(tx, access, id, new PrinterControl { Action = control, Reason = input.Reason }), ct);

        Task Update(string id, Func<IReadOnlyList<string>, PrinterInput> change) => db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, DirectoryStamp);
            await UpdateCoreAsync(tx, access, id, change(await TagNamesAsync(tx, id)), null);
        }, ct);
    }

    /// <summary>Zeilen für Zählungen je Gruppe und Zustand.</summary>
    internal async Task<IReadOnlyList<CountRow>> CountRowsAsync(IAccess access, CancellationToken ct)
    {
        var limits = await status.LimitsAsync(ct);
        var (condition, groups) = access.PrinterGroups(PrinterRight.See).Sql("p.group_id", "groups");
        return await db.ReadAsync(r => r.QueryAsync<CountRow>(
            $"""
            SELECT p.group_id, {StatusLimits.HealthSql} AS health, p.enabled, p.held, CASE WHEN p.redirect_to_id IS NULL THEN 0 ELSE 1 END AS redirected
            FROM printers p LEFT JOIN printer_status s ON s.printer_id = p.id WHERE {condition}
            """, new { groups, nextBefore = limits.NextBefore, checkedBefore = limits.CheckedBefore }), ct);
    }

    internal static PrinterCounts Count(IReadOnlyCollection<CountRow> rows)
    {
        int Of(string health) => rows.Count(r => r.Enabled && r.Health == health);
        return new PrinterCounts
        {
            Total = rows.Count, Ready = Of("ready"), Warning = Of("warning"), Error = Of("error"), Offline = Of("offline"), Unknown = Of("unknown"),
            Disabled = rows.Count(r => !r.Enabled), Held = rows.Count(r => r.Held), Redirected = rows.Count(r => r.Redirected),
        };
    }

    // --- Lesen ---

    private static async Task<(string Where, object Args)> WhereAsync(DbSession session, IAccess access, string? group, StatusLimits limits)
    {
        var (condition, groups) = access.PrinterGroups(PrinterRight.See).Sql("p.group_id", "groups");
        IReadOnlyList<string> tree = [];
        if (group == "none") condition += " AND p.group_id IS NULL";
        else if (!string.IsNullOrEmpty(group))
        {
            tree = PrinterGroupTree.Below(await PrinterGroupTree.NodesAsync(session), group);
            condition += " AND p.group_id {IN tree}";
        }
        return (condition, new { groups, tree = JsonList.Of(tree), nextBefore = limits.NextBefore, checkedBefore = limits.CheckedBefore });
    }

    private async Task<PrinterDetail> DetailAsync(DbSession session, IAccess access, string id, StatusLimits limits)
    {
        var p = await session.FirstAsync<PrinterRow>($"SELECT {ListColumns}, f.name AS profile_name, f.settings AS profile_settings FROM {ListTables} LEFT JOIN printer_profiles f ON f.id = p.print_profile_id WHERE p.id = @id", new { id })
            ?? throw CommonErrors.NotFound.Error();
        var tags = await TagsOfAsync(session, [id]);
        var members = p.Way != PrinterConnection.Group ? [] : await session.QueryAsync<PrinterRow>(
            $"SELECT {ListColumns} FROM printer_members m JOIN {ListTables.Replace("printers p LEFT", "printers p ON p.id = m.member_id LEFT", StringComparison.Ordinal)} WHERE m.pool_id = @id ORDER BY m.position", new { id });
        var pools = await session.QueryAsync<RefRow>("SELECT p.id, p.name, p.group_id FROM printer_members m JOIN printers p ON p.id = m.pool_id WHERE m.member_id = @id ORDER BY p.name_key", new { id });
        var sources = await session.QueryAsync<RefRow>("SELECT id, name, group_id FROM printers WHERE redirect_to_id = @id ORDER BY name_key", new { id });
        bool Sees(string? groupId) => access.HasPrinterGroup(groupId, PrinterRight.See);
        var item = Item(p, access, limits, tags);
        return new PrinterDetail
        {
            Id = item.Id, Name = item.Name, Description = item.Description, Location = item.Location, Group = item.Group, Connection = item.Connection, Address = item.Address, ViaComputer = item.ViaComputer, Computer = item.Computer, Site = item.Site, Language = item.Language,
            DeviceProfile = item.DeviceProfile, Manufacturer = item.Manufacturer, Model = item.Model, Dpi = item.Dpi, Enabled = item.Enabled, Held = item.Held, Redirected = item.Redirected, RedirectTo = item.RedirectTo,
            BlockedForAutomation = item.BlockedForAutomation, Tags = item.Tags, MemberCount = item.MemberCount, SettingsSource = item.SettingsSource, Status = item.Status, Rights = item.Rights,
            CreatedAt = item.CreatedAt, Version = item.Version,
            CertificateSha256 = p.CertificateSha256, Heads = p.Heads, HeadWidthMm = p.HeadWidthMm, Fonts = SetzereiJson.ReadList(p.Fonts), ControlReason = p.ControlReason,
            ControlledBy = PrincipalRef.FromColumn(p.ControlledBy), ControlledAt = p.ControlledAt, GroupMode = EnumText.Parse<PrinterGroupMode>(p.GroupMode),
            Members = [.. members.Where(m => Sees(m.GroupId)).Select(m => new PrinterMember(m.Id, m.Name, PrinterStatusService.View(m.ToStatus(), limits).Health, m.Enabled, m.Held))],
            MemberOf = [.. pools.Where(x => Sees(x.GroupId)).Select(x => x.ToRef())], RedirectedFrom = [.. sources.Where(x => Sees(x.GroupId)).Select(x => x.ToRef())],
            Hidden = new HiddenPrinters(members.Count(m => !Sees(m.GroupId)), pools.Count(x => !Sees(x.GroupId)), sources.Count(x => !Sees(x.GroupId))), Settings = p.Own,
            PrintProfile = p.PrintProfileId is null ? null : new NamedRef(p.PrintProfileId, p.ProfileName ?? ""), EffectiveSettings = p.Effective, LoadedMedia = SetzereiJson.Read<PrinterMedia>(p.LoadedMedia),
            ReportsStatus = p.Way == PrinterConnection.Group || status.Reports(p), CreatedBy = PrincipalRef.FromColumn(p.CreatedBy), UpdatedAt = p.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(p.UpdatedBy),
        };
    }

    private static PrinterItem Item(PrinterRow p, IAccess access, StatusLimits limits, ILookup<string, string> tags) => new()
    {
        Id = p.Id, Name = p.Name, Description = p.Description, Location = p.Location, Group = p.GroupId is null ? null : new NamedRef(p.GroupId, p.GroupName ?? ""), Connection = p.Way, Address = p.Address,
        ViaComputer = p.ComputerId is not null, Computer = SeesComputer(p, access) ? new NamedRef(p.ComputerId!, p.ComputerName ?? "") : null, Site = SeesComputer(p, access) && p.SiteId is not null ? new NamedRef(p.SiteId, p.SiteName ?? "") : null,
        Language = p.Speech, DeviceProfile = p.DeviceProfile, Manufacturer = p.Manufacturer, Model = p.Model, Dpi = p.Dpi, Enabled = p.Enabled, Held = p.Held,
        Redirected = p.RedirectToId is not null, RedirectTo = p.RedirectToId is null || !access.HasPrinterGroup(p.RedirectGroupId, PrinterRight.See) ? null : new NamedRef(p.RedirectToId, p.RedirectName ?? ""),
        BlockedForAutomation = p.BlockedAutomation, Tags = [.. tags[p.Id]], MemberCount = p.MemberCount,
        SettingsSource = EnumText.Parse<PrinterSettingsSource>(p.SettingsSource), Status = PrinterStatusService.View(p.ToStatus(), limits),
        Rights = [.. Enum.GetValues<PrinterRight>().Where(right => access.HasPrinterGroup(p.GroupId, right))], CreatedAt = p.CreatedAt, Version = p.Version,
    };

    private static bool SeesComputer(PrinterRow p, IAccess access) => p.ComputerId is not null && access.HasPrinterGroup(p.ComputerGroupId, PrinterRight.See);

    private static async Task<ILookup<string, string>> TagsOfAsync(DbSession session, IEnumerable<string> ids) => (await session.QueryAsync<TagRow>(
        "SELECT printer_id, tag FROM printer_tags WHERE printer_id {IN ids} ORDER BY tag_key", new { ids = JsonList.Of(ids) })).ToLookup(t => t.PrinterId, t => t.Tag, StringComparer.Ordinal);

    private static Task<IReadOnlyList<string>> TagNamesAsync(DbSession session, string id) => session.QueryAsync<string>("SELECT tag FROM printer_tags WHERE printer_id = @id ORDER BY tag_key", new { id });

    /// <summary>Schlagwörter vergleichen ohne Rücksicht auf Groß- und Kleinschreibung, wie sie gespeichert sind.</summary>
    private static ListQuery FoldTags(ListQuery query) => query with { Filters = [.. query.Filters.Select(f => f.Field == "tag" && f.Condition is not ("null" or "!null") ? f with { Condition = NameKey.Fold(f.Condition) } : f)] };

    // --- Ändern ---

    private object Values(PrinterRow p, string by) => new
    {
        p.Id, p.Name, nameKey = NameKey.Of(p.Name), p.Description, p.Location, p.GroupId, p.ComputerId, p.Connection, p.Address, p.AddressKey, p.CertificateSha256, p.Language, p.DeviceProfile, p.Manufacturer, p.Model, p.Dpi,
        p.Heads, p.HeadWidthMm, p.Fonts, p.Enabled, p.GroupMode, p.SettingsSource, p.Settings, p.PrintProfileId, p.LoadedMedia, p.Version, now = clock.UnixMs, by,
    };

    private async Task UpdateCoreAsync(DbTx tx, IAccess access, string id, PrinterInput input, int? version)
    {
        await stamps.BumpAsync(tx, DirectoryStamp);
        var old = await LoadAsync(tx, access, id, version);
        access.RequirePrinterGroup(old.GroupId, PrinterRight.Manage);
        var printer = await ApplyAsync(tx, access, old, input);
        var changes = new AuditChanges();
        await RelationsAsync(tx, access, printer, input, changes);
        await DescribeAsync(tx, old, printer, changes);
        if (!changes.Any) return;
        await tx.ExecuteOneAsync(
            """
            UPDATE printers SET name = @Name, name_key = @nameKey, description = @Description, location = @Location, group_id = @GroupId, computer_id = @ComputerId, connection = @Connection, address = @Address, address_key = @AddressKey,
                certificate_sha256 = @CertificateSha256, language = @Language, device_profile = @DeviceProfile, manufacturer = @Manufacturer, model = @Model, dpi = @Dpi, heads = @Heads,
                head_width_mm = @HeadWidthMm, fonts = @Fonts, enabled = @Enabled, group_mode = @GroupMode, settings_source = @SettingsSource, settings = @Settings, print_profile_id = @PrintProfileId,
                loaded_media = @LoadedMedia, updated_at = @now, updated_by = @by, version = version + 1
            WHERE id = @Id AND version = @Version
            """, Values(printer, access.Actor.ToRef().ToColumn()));
        var otherDevice = old.AddressKey != printer.AddressKey || old.Connection != printer.Connection;
        if (otherDevice || old.Language != printer.Language || old.DeviceProfile != printer.DeviceProfile || old.CertificateSha256 != printer.CertificateSha256 || old.Enabled != printer.Enabled)
            await status.ResetAsync(tx, id, otherDevice || old.Enabled != printer.Enabled);
        if (printer.Way == PrinterConnection.Group) await status.RefreshPoolAsync(tx, id);
        foreach (var pool in await PrinterStatusService.PoolsOfAsync(tx, id))
        {
            await tx.ExecuteAsync("UPDATE printers SET language = @Language, device_profile = @DeviceProfile, dpi = @Dpi WHERE id = @pool AND (SELECT m.member_id FROM printer_members m WHERE m.pool_id = @pool ORDER BY m.position LIMIT 1) = @Id",
                new { pool, printer.Language, printer.DeviceProfile, printer.Dpi, printer.Id });
            await status.RefreshPoolAsync(tx, pool);
        }
        await RecordAsync(tx, access, "printer.updated", printer, changes, "updated", old.GroupId);
    }

    private static async Task<PrinterRow> LoadAsync(DbSession session, IAccess access, string id, int? version)
    {
        var printer = await PrinterStore.FindAsync(session, id) ?? throw CommonErrors.NotFound.Error();
        access.RequirePrinterGroup(printer.GroupId, PrinterRight.See);
        return version is null || printer.Version == version ? printer : throw CommonErrors.Changed.With(("version", printer.Version));
    }

    /// <summary>Prüft Rechte und Angaben und liefert den neuen Stand, ohne etwas zu schreiben.</summary>
    internal async Task<PrinterRow> ApplyAsync(DbSession session, IAccess access, PrinterRow? old, PrinterInput input)
    {
        var validation = new Validation();
        var printer = old is null ? new PrinterRow { Id = Ids.New(), Version = 1 } : old with { };
        var way = input.Connection.Or(old?.Way ?? PrinterConnection.Network);
        if (!Enum.IsDefined(way) || (old is not null && (way == PrinterConnection.Group) != (old.Way == PrinterConnection.Group))) validation.Add("connection", "common.unknownValue");
        if (way == PrinterConnection.File && old?.Way != way && !options.Demo && (await settings.GetAsync<GeneralSettings>(session)).EnvironmentKind == EnvironmentKind.Production)
            validation.Add("connection", "printers.fileOnlyForTests");

        printer.Connection = EnumText.Of(way);
        if (old is null || input.Name.HasValue) printer.Name = validation.Required("name", input.Name.Value, 100);
        if (input.Description.HasValue) printer.Description = validation.Text("description", input.Description.Value, 1000, multiline: true);
        if (input.Location.HasValue) printer.Location = validation.Text("location", input.Location.Value, 200);
        if (input.Manufacturer.HasValue) printer.Manufacturer = validation.Text("manufacturer", input.Manufacturer.Value, 100);
        if (input.Model.HasValue) printer.Model = validation.Text("model", input.Model.Value, 100);
        if (input.Enabled.HasValue) printer.Enabled = input.Enabled.Value;
        if (input.GroupId.HasValue) printer.GroupId = string.IsNullOrEmpty(input.GroupId.Value) ? null : input.GroupId.Value;
        if (input.GroupMode.HasValue) printer.GroupMode = EnumText.Of(input.GroupMode.Value);

        if (way == PrinterConnection.Group)
        {
            (printer.Address, printer.AddressKey, printer.CertificateSha256, printer.ComputerId) = ("", null, null, null);
            await ApplyPoolAsync(session, access, printer, old, input, validation);
        }
        else
        {
            if (input.ComputerId.HasValue) printer.ComputerId = string.IsNullOrEmpty(input.ComputerId.Value) ? null : input.ComputerId.Value;
            ApplyAddress(printer, old, way, input, validation);
            if (printer.ComputerId is not null && (old is null || old.AddressKey != printer.AddressKey || old.Connection != printer.Connection)) await RequireComputerAsync(session, access, printer.ComputerId, validation);
            ApplyDevice(printer, old, way, input, validation);
        }
        await ApplySettingsAsync(session, printer, input, validation);
        if (input.Tags.HasValue) Tags(input.Tags.Value, validation);

        // Rechte erst nach dem neuen Stand: Nur was sich wirklich ändert, braucht das Recht dazu.
        var moved = old is not null && old.GroupId != printer.GroupId;
        if (moved) access.Require(Permissions.PrintersManageGroups);
        if (old is not null && Core(old) != Core(printer)) access.Require(Permissions.PrintersManage);
        if (old is null || moved)
        {
            if (printer.GroupId is not null && (!access.HasPrinterGroup(printer.GroupId, PrinterRight.See) || await session.ScalarAsync<long>("SELECT COUNT(*) FROM printer_groups WHERE id = @GroupId", new { printer.GroupId }) == 0))
                validation.Add("groupId", "common.unknownReference");
            else if (!access.HasPrinterGroup(printer.GroupId, PrinterRight.Manage)) validation.Add("groupId", printer.GroupId is null ? "printers.groupRequired" : "printers.groupForbidden");
        }
        validation.ThrowIfInvalid();

        if (printer.AddressKey is not null && printer.AddressKey != old?.AddressKey
            && await session.FirstAsync<PrinterRow>("SELECT * FROM printers WHERE address_key = @AddressKey AND id <> @Id", new { printer.AddressKey, printer.Id }) is { } same)
        {
            var known = access.HasPrinterGroup(same.GroupId, PrinterRight.See);
            throw PrinterErrors.AddressTaken.ForField("address", null, ("known", known), ("name", known ? same.Name : ""));
        }
        if (old is not null && (old.Language != printer.Language || old.Dpi != printer.Dpi)) await RequireCompatibleAsync(session, access, printer);
        if (old is { Enabled: true } && !printer.Enabled)
        {
            var sources = await session.QueryAsync<RefRow>("SELECT id, name, group_id FROM printers WHERE redirect_to_id = @Id ORDER BY name_key", new { printer.Id });
            if (sources.Count > 0) throw PrinterErrors.InUse.With(("names", Names(access, sources)), ("count", sources.Count));
        }
        return printer;

        static (string, string, string, string?, string?, string, string?, int, int, double?, string, string?, string?, string) Core(PrinterRow p) =>
            (p.Name, p.Connection, p.Address, p.ComputerId, p.CertificateSha256, p.Language, p.DeviceProfile, p.Dpi, p.Heads, p.HeadWidthMm, p.Fonts, p.Manufacturer, p.Model, p.GroupMode);
    }

    /// <summary>Wer an einem Computer Drucker einrichtet, muss auch dessen Gruppe verwalten.</summary>
    private static async Task RequireComputerAsync(DbSession session, IAccess access, string computerId, Validation validation)
    {
        if (await Computers.ComputerStore.FindAsync(session, computerId) is not { } computer || !access.HasPrinterGroup(computer.GroupId, PrinterRight.See)) validation.Add("computerId", "common.unknownReference");
        else if (!access.HasPrinterGroup(computer.GroupId, PrinterRight.Manage)) validation.Add("computerId", "printers.computerForbidden");
    }

    private static void ApplyAddress(PrinterRow printer, PrinterRow? old, PrinterConnection way, PrinterInput input, Validation validation)
    {
        if (old is null || input.Address.HasValue || old.Way != way || old.ComputerId != printer.ComputerId)
        {
            var text = input.Address.Or(old?.Address);
            if (string.IsNullOrWhiteSpace(text)) validation.Add("address", "common.required");
            else if (way == PrinterConnection.File && printer.ComputerId is not null) validation.Add("connection", "printers.fileNotViaComputer");
            else if ((printer.ComputerId is null ? PrinterAddress.Parse(way, text) : PrinterAddress.AtComputer(way, text, printer.ComputerId)) is { } address) (printer.Address, printer.AddressKey) = (address.Text, address.Key);
            else validation.Add("address", way switch
            {
                PrinterConnection.Lpr => "printers.addressLprInvalid",
                PrinterConnection.System => printer.ComputerId is null ? "printers.addressSystemInvalid" : "printers.addressQueueInvalid",
                PrinterConnection.File => "printers.addressFileInvalid",
                _ => "printers.addressInvalid",
            });
        }
        if (way != PrinterConnection.Tls)
        {
            printer.CertificateSha256 = null;
            return;
        }
        if (input.CertificateSha256.HasValue) printer.CertificateSha256 = TlsTransport.NormalizeFingerprint(input.CertificateSha256.Value);
        if (printer.CertificateSha256 is null) validation.Add("certificateSha256", string.IsNullOrWhiteSpace(input.CertificateSha256.Value) ? "printers.certificateRequired" : "printers.certificateInvalid");
    }

    private static void ApplyDevice(PrinterRow printer, PrinterRow? old, PrinterConnection way, PrinterInput input, Validation validation)
    {
        var language = input.Language.Or(old?.Speech ?? PrinterLanguage.Zpl);
        if (!PrinterCatalog.IsKnown(language)) validation.Add("language", "common.unknownValue");
        else if (language == PrinterLanguage.Raster && way != PrinterConnection.System) validation.Add("language", "printers.rasterOnlySystem");
        // Das Rasterformat eines Systemtreibers entsteht nur auf dem Rechner, an dem der Treiber liegt.
        else if (language == PrinterLanguage.Raster && printer.ComputerId is not null) validation.Add("language", "printers.rasterNotViaComputer");
        printer.Language = EnumText.Of(language);
        if (input.DeviceProfile.HasValue) printer.DeviceProfile = string.IsNullOrEmpty(input.DeviceProfile.Value) ? null : input.DeviceProfile.Value;
        // Neue Sprache ohne neue Familie: Die alte passt nicht mehr.
        else if (old is not null && old.Speech != language) printer.DeviceProfile = null;
        var profile = PrinterCatalog.Profile(printer.DeviceProfile, language);
        if (printer.DeviceProfile is not null && profile is null) validation.Add("deviceProfile", "printers.deviceProfileMismatch");
        if (old is null || input.Dpi.HasValue) printer.Dpi = input.Dpi.Or(profile?.Resolutions.FirstOrDefault() ?? 203);
        validation.Range("dpi", printer.Dpi, 72, 2400);
        if (profile is { Resolutions.Count: > 0 } && !profile.Resolutions.Contains(printer.Dpi)) validation.Add("dpi", "printers.dpiNotSupported", ("dpis", string.Join(", ", profile.Resolutions)));
        if (input.Heads.HasValue) printer.Heads = input.Heads.Value;
        validation.Range("heads", printer.Heads, 1, 8);
        if (input.HeadWidthMm.HasValue) printer.HeadWidthMm = input.HeadWidthMm.Value;
        if (printer.Heads <= 1) printer.HeadWidthMm = null;
        else if (printer.HeadWidthMm is not (>= 10 and <= 500)) validation.Add("headWidthMm", "common.outOfRange", ("min", 10), ("max", 500));
        if (input.Fonts.HasValue)
        {
            var fonts = (input.Fonts.Value ?? []).Select(f => f?.Trim() ?? "").Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (fonts.Count > 200) validation.Add("fonts", "common.tooMany", ("max", 200));
            foreach (var font in fonts) validation.Text("fonts", font, 100);
            printer.Fonts = SetzereiJson.Write(fonts);
        }
    }

    /// <summary>Ein Verbund spricht die Sprache seiner Mitglieder; alle müssen dieselben Druckdaten verstehen.</summary>
    private static async Task ApplyPoolAsync(DbSession session, IAccess access, PrinterRow pool, PrinterRow? old, PrinterInput input, Validation validation)
    {
        if (old is not null && !input.MemberIds.HasValue) return;
        var ids = await MembersAsync(session, access, pool.Id, input.MemberIds.Value ?? []);
        if (ids.Count == 0)
        {
            validation.Add("memberIds", "printers.membersRequired");
            pool.Language = EnumText.Of(PrinterLanguage.Zpl);
            return;
        }
        if (ids.Count > MaxMembers) validation.Add("memberIds", "common.tooMany", ("max", MaxMembers));
        var members = (await PrinterStore.QueryAsync(session, "p.id {IN ids}", new { ids = JsonList.Of(ids) })).ToDictionary(p => p.Id, StringComparer.Ordinal);
        var current = old is null ? [] : (await PrinterStore.MembersAsync(session, [pool.Id]))[pool.Id].ToHashSet(StringComparer.Ordinal);
        var known = ids.Where(id => members.TryGetValue(id, out var m) && (current.Contains(id) || access.HasPrinterGroup(m.GroupId, PrinterRight.See))).Select(id => members[id]).ToList();
        if (known.Count < ids.Count) validation.Add("memberIds", "common.unknownReference");
        if (known.Any(m => m.Way == PrinterConnection.Group)) validation.Add("memberIds", "printers.memberIsPool");
        if (known.Any(m => !current.Contains(m.Id) && !access.HasPrinterGroup(m.GroupId, PrinterRight.Manage))) validation.Add("memberIds", "printers.memberForbidden");
        if (known.Count == 0)
        {
            pool.Language = EnumText.Of(PrinterLanguage.Zpl);
            return;
        }
        var first = known[0];
        (pool.Language, pool.DeviceProfile, pool.Dpi) = (first.Language, first.DeviceProfile, first.Dpi);
        if (known.FirstOrDefault(m => m.Language != first.Language || m.Dpi != first.Dpi) is { } other) validation.Add("memberIds", "printers.membersDiffer", ("name", NameOf(first)), ("other", NameOf(other)));

        string NameOf(PrinterRow p) => Names(access, [new RefRow { Name = p.Name, GroupId = p.GroupId }]);
    }

    private static async Task ApplySettingsAsync(DbSession session, PrinterRow printer, PrinterInput input, Validation validation)
    {
        if (input.SettingsSource.HasValue)
        {
            if (!Enum.IsDefined(input.SettingsSource.Value)) validation.Add("settingsSource", "common.unknownValue");
            else printer.SettingsSource = EnumText.Of(input.SettingsSource.Value);
        }
        if (input.Settings.HasValue) printer.Settings = SetzereiJson.Write(PrintSettings.Checked(input.Settings.Value, validation));
        if (input.PrintProfileId.HasValue) printer.PrintProfileId = string.IsNullOrEmpty(input.PrintProfileId.Value) ? null : input.PrintProfileId.Value;
        if (printer.SettingsSource != "profile") printer.PrintProfileId = null; // sonst ließe sich ein ungenutztes Profil nicht löschen
        else if (printer.PrintProfileId is null) validation.Add("printProfileId", "common.required");
        else if (await session.ScalarAsync<long>("SELECT COUNT(*) FROM printer_profiles WHERE id = @PrintProfileId", new { printer.PrintProfileId }) == 0) validation.Add("printProfileId", "common.unknownReference");
        if (input.LoadedMedia.HasValue) printer.LoadedMedia = PrinterMedia.Checked(input.LoadedMedia.Value, validation) is { } media ? SetzereiJson.Write(media) : null;
    }

    /// <summary>Namen für eine Meldung; Drucker, die der Handelnde nicht sehen darf, stehen nur als Auslassung da.</summary>
    private static string Names(IAccess access, IReadOnlyCollection<RefRow> printers)
    {
        var seen = printers.Where(p => access.HasPrinterGroup(p.GroupId, PrinterRight.See)).Select(p => p.Name).ToList();
        return string.Join(", ", seen.Count < printers.Count ? seen.Append("…") : seen);
    }

    /// <summary>
    /// Mitglieder nach einer Änderung: die genannten, dazu bisherige, die der Handelnde nicht sieht und deshalb nicht nennen konnte, an ihrem Platz.
    /// </summary>
    private static async Task<List<string>> MembersAsync(DbSession session, IAccess access, string poolId, IReadOnlyList<string> given)
    {
        var wanted = given.Distinct(StringComparer.Ordinal).ToList();
        var current = (await PrinterStore.MembersAsync(session, [poolId]))[poolId].ToList();
        if (current.Count == 0) return wanted;
        var rows = (await PrinterStore.QueryAsync(session, "p.id {IN ids}", new { ids = JsonList.Of(current) })).ToDictionary(p => p.Id, StringComparer.Ordinal);
        for (var i = 0; i < current.Count; i++)
        {
            if (!wanted.Contains(current[i]) && !access.HasPrinterGroup(rows[current[i]].GroupId, PrinterRight.See)) wanted.Insert(Math.Min(i, wanted.Count), current[i]);
        }
        return wanted;
    }

    /// <summary>Drucker, mit denen dieser Aufträge tauscht, müssen dieselben Druckdaten verstehen.</summary>
    private static async Task RequireCompatibleAsync(DbSession session, IAccess access, PrinterRow printer)
    {
        var others = await PrinterStore.QueryAsync(session,
            """
            p.id <> @Id AND (p.redirect_to_id = @Id OR p.id = @RedirectToId OR p.id IN (SELECT o.member_id FROM printer_members m JOIN printer_members o ON o.pool_id = m.pool_id WHERE m.member_id = @Id))
            """, new { printer.Id, RedirectToId = printer.RedirectToId ?? "" });
        var different = others.Where(o => o.Language != printer.Language || o.Dpi != printer.Dpi).Select(o => new RefRow { Id = o.Id, Name = o.Name, GroupId = o.GroupId }).ToList();
        if (different.Count > 0) throw PrinterErrors.Incompatible.With(("names", Names(access, different)), ("count", different.Count));
    }

    /// <summary>Mitglieder und Schlagwörter: eigene Tabellen.</summary>
    private static async Task RelationsAsync(DbTx tx, IAccess access, PrinterRow printer, PrinterInput input, AuditChanges changes)
    {
        if (printer.Way == PrinterConnection.Group && input.MemberIds.HasValue)
        {
            var wanted = await MembersAsync(tx, access, printer.Id, input.MemberIds.Value ?? []);
            var current = (await PrinterStore.MembersAsync(tx, [printer.Id]))[printer.Id].ToList();
            if (!current.SequenceEqual(wanted))
            {
                var names = (await PrinterStore.QueryAsync(tx, "p.id {IN ids}", new { ids = JsonList.Of(wanted.Union(current)) })).ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
                await tx.ExecuteAsync("DELETE FROM printer_members WHERE pool_id = @Id", new { printer.Id });
                for (var i = 0; i < wanted.Count; i++) await tx.ExecuteAsync("INSERT INTO printer_members (pool_id, member_id, position) VALUES (@Id, @member, @i)", new { printer.Id, member = wanted[i], i });
                changes.Add("printerMembers", current.Select(id => names.GetValueOrDefault(id, id)).ToList(), wanted.Select(id => names.GetValueOrDefault(id, id)).ToList());
            }
        }
        if (input.Tags.HasValue)
        {
            var wanted = Tags(input.Tags.Value, new Validation());
            var current = await TagNamesAsync(tx, printer.Id);
            if (!current.Order(StringComparer.Ordinal).SequenceEqual(wanted.Order(StringComparer.Ordinal)))
            {
                await tx.ExecuteAsync("DELETE FROM printer_tags WHERE printer_id = @Id", new { printer.Id });
                foreach (var tag in wanted) await tx.ExecuteAsync("INSERT INTO printer_tags (printer_id, tag, tag_key) VALUES (@Id, @tag, @key)", new { printer.Id, tag, key = NameKey.Of(tag) });
                changes.Add("tags", current, wanted);
            }
        }
    }

    /// <summary>Unterschiede für den Systemverlauf, mit Namen statt Kennungen.</summary>
    private static async Task DescribeAsync(DbTx tx, PrinterRow old, PrinterRow now, AuditChanges changes)
    {
        changes.Add("name", Blank(old.Name), now.Name).Add("description", old.Description, now.Description).Add("location", old.Location, now.Location)
            .Add("connection", Blank(old.Connection), now.Connection).Add("address", Blank(old.Address), Blank(now.Address)).Add("certificateSha256", old.CertificateSha256, now.CertificateSha256)
            .Add("printerLanguage", Blank(old.Language), now.Language).Add("deviceProfile", old.DeviceProfile, now.DeviceProfile).Add("manufacturer", old.Manufacturer, now.Manufacturer)
            .Add("model", old.Model, now.Model).Add("dpi", old.Dpi, now.Dpi).Add("enabled", old.Enabled, now.Enabled).Add("settingsSource", Blank(old.SettingsSource), now.SettingsSource)
            .Add("fonts", SetzereiJson.ReadList(old.Fonts), SetzereiJson.ReadList(now.Fonts)).Add("loadedMedia", Media(old), Media(now));
        if (old.Heads != now.Heads || old.HeadWidthMm != now.HeadWidthMm) changes.Add("heads", old.Heads, now.Heads).Add("headWidthMm", old.HeadWidthMm, now.HeadWidthMm);
        if (now.Way == PrinterConnection.Group) changes.Add("groupMode", Blank(old.GroupMode), now.GroupMode);
        if (old.GroupId != now.GroupId) changes.Add("printerGroup", await NameAsync("printer_groups", old.GroupId), await NameAsync("printer_groups", now.GroupId));
        if (old.ComputerId != now.ComputerId) changes.Add("computer", await NameAsync("computers", old.ComputerId), await NameAsync("computers", now.ComputerId));
        if (old.PrintProfileId != now.PrintProfileId) changes.Add("printProfile", await NameAsync("printer_profiles", old.PrintProfileId), await NameAsync("printer_profiles", now.PrintProfileId));
        PrintProfileService.Describe(old.Own, now.Own, changes);

        async Task<string?> NameAsync(string table, string? id) => id is null ? null : await tx.ScalarAsync<string>($"SELECT name FROM {table} WHERE id = @id", new { id });
        static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;
        static string? Media(PrinterRow p) => SetzereiJson.Read<PrinterMedia>(p.LoadedMedia) is not { } m ? null : string.Join(" · ", new[]
        {
            m.Name, m.WidthMm is null && m.LengthMm is null ? null : FormattableString.Invariant($"{m.WidthMm?.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) ?? "?"} × {m.LengthMm?.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) ?? "∞"} mm"),
        }.OfType<string>());
    }

    private async Task DeleteCoreAsync(IAccess access, string id, int? version, CancellationToken ct)
    {
        access.Require(Permissions.PrintersManage);
        await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, DirectoryStamp);
            var printer = await LoadAsync(tx, access, id, version);
            access.RequirePrinterGroup(printer.GroupId, PrinterRight.Manage);
            var users = await tx.QueryAsync<RefRow>(
                "SELECT p.id, p.name, p.group_id FROM printers p WHERE p.redirect_to_id = @id OR p.id IN (SELECT m.pool_id FROM printer_members m WHERE m.member_id = @id) ORDER BY p.name_key", new { id });
            if (users.Count > 0) throw PrinterErrors.InUse.With(("names", Names(access, users)), ("count", users.Count));
            await tx.ExecuteOneAsync("DELETE FROM printers WHERE id = @id", new { id });
            await RecordAsync(tx, access, "printer.deleted", printer, new AuditChanges(), "deleted");
        }, ct);
    }

    private async Task ControlCoreAsync(DbTx tx, IAccess access, string id, PrinterControl input)
    {
        await stamps.BumpAsync(tx, DirectoryStamp);
        var old = await LoadAsync(tx, access, id, null);
        access.RequirePrinterGroup(old.GroupId, PrinterRight.Control);
        var validation = new Validation();
        if (input.Action is null || !Enum.IsDefined(input.Action.Value)) validation.Add("action", input.Action is null ? "common.required" : "common.unknownValue");
        var reason = validation.Text("reason", input.Reason, 300);
        validation.ThrowIfInvalid();
        var automation = input.Action is PrinterControlAction.BlockAutomation or PrinterControlAction.AllowAutomation;
        // Halten und umleiten wirken an der Warteschlange; ein Verbund hat keine, nur seine Mitglieder.
        if (old.Way == PrinterConnection.Group && !automation) throw PrinterErrors.NoQueue.Error();
        var printer = old with { };
        switch (input.Action)
        {
            case PrinterControlAction.Hold: printer.Held = true; break;
            case PrinterControlAction.Resume: printer.Held = false; break;
            case PrinterControlAction.Redirect: printer.RedirectToId = await RedirectTargetAsync(tx, access, old, input.TargetId); break;
            case PrinterControlAction.EndRedirect: printer.RedirectToId = null; break;
            case PrinterControlAction.BlockAutomation: printer.BlockedAutomation = true; break;
            case PrinterControlAction.AllowAutomation: printer.BlockedAutomation = false; break;
        }
        var changes = new AuditChanges().Add("held", old.Held, printer.Held).Add("blockedForAutomation", old.BlockedAutomation, printer.BlockedAutomation);
        if (old.RedirectToId != printer.RedirectToId) changes.Add("redirectTo", await NameAsync(old.RedirectToId), await NameAsync(printer.RedirectToId));
        var active = printer.Held || printer.RedirectToId is not null;
        if (input.Action is PrinterControlAction.Hold or PrinterControlAction.Redirect) printer.ControlReason = reason;
        else if (!active) printer.ControlReason = null;
        changes.Add("reason", old.ControlReason, printer.ControlReason);
        if (!changes.Any) return;
        var by = access.Actor.ToRef().ToColumn();
        await tx.ExecuteOneAsync(
            """
            UPDATE printers SET held = @Held, redirect_to_id = @RedirectToId, blocked_automation = @BlockedAutomation, control_reason = @ControlReason, controlled_at = @at, controlled_by = @who,
                updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id
            """,
            new
            {
                printer.Id, printer.Held, printer.RedirectToId, printer.BlockedAutomation, printer.ControlReason, now = clock.UnixMs, by,
                at = automation ? old.ControlledAt?.ToUnixTimeMilliseconds() : active ? clock.UnixMs : null, who = automation ? old.ControlledBy : active ? by : null,
            });
        if (old.Held != printer.Held) foreach (var pool in await PrinterStatusService.PoolsOfAsync(tx, id)) await status.RefreshPoolAsync(tx, pool);
        await RecordAsync(tx, access, "printer." + EnumText.Of(input.Action!.Value), printer, changes, "control");

        async Task<string?> NameAsync(string? target) => target is null ? null : await tx.ScalarAsync<string>("SELECT name FROM printers WHERE id = @target", new { target });
    }

    /// <summary>Eine Umleitung führt immer genau einen Schritt weit und zu einem Drucker, der dieselben Druckdaten versteht.</summary>
    private static async Task<string> RedirectTargetAsync(DbTx tx, IAccess access, PrinterRow printer, string? targetId)
    {
        var validation = new Validation();
        const string field = "targetId";
        if (string.IsNullOrEmpty(targetId)) validation.Add(field, "common.required").ThrowIfInvalid();
        var target = await PrinterStore.FindAsync(tx, targetId!);
        if (target is null || !access.HasPrinterGroup(target.GroupId, PrinterRight.See)) validation.Add(field, "common.unknownReference").ThrowIfInvalid();
        if (!access.HasPrinterGroup(target!.GroupId, PrinterRight.Control)) validation.Add(field, "printers.redirectForbidden");
        else if (target.Id == printer.Id) validation.Add(field, "printers.redirectSelf");
        else if (target.Way == PrinterConnection.Group) validation.Add(field, "printers.redirectPool");
        else if (!target.Enabled) validation.Add(field, "printers.redirectDisabled");
        else if (target.RedirectToId is not null || await tx.ScalarAsync<long>("SELECT COUNT(*) FROM printers WHERE redirect_to_id = @Id", new { printer.Id }) > 0) validation.Add(field, "printers.redirectChain");
        else if (target.Language != printer.Language || target.Dpi != printer.Dpi) validation.Add(field, "printers.redirectDiffers");
        validation.ThrowIfInvalid();
        return target.Id;
    }

    private async Task CheckCoreAsync(IAccess access, string id, CancellationToken ct)
    {
        var info = await db.ReadAsync(async r => (await store.InfosAsync(r, [await LoadAsync(r, access, id, null)]))[0], ct);
        await status.CheckNowAsync(info, ct);
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, PrinterRow printer, AuditChanges changes, string change, string? oldGroup = null)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("printers", action) { Target = new AuditTarget("printer", printer.Id, printer.Name), Changes = changes.Items });
        events.PublishAfter(tx, PrintersModule.Topic, new { type = "printer", id = printer.Id, change }, PrinterStatusService.Scope(printer.GroupId));
        // Wer den Drucker nur in der alten Gruppe sah, muss erfahren, dass er weg ist.
        if (change == "updated" && oldGroup != printer.GroupId) events.PublishAfter(tx, PrintersModule.Topic, new { type = "printer", id = printer.Id, change = "moved" }, PrinterStatusService.Scope(oldGroup));
    }

    private static List<string> Tags(IReadOnlyList<string>? tags, Validation validation)
    {
        var list = (tags ?? []).Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(TagComparer.Instance).ToList();
        if (list.Count > MaxTags) validation.Add("tags", "common.tooMany", ("max", MaxTags));
        foreach (var tag in list)
        {
            validation.Text("tags", tag, MaxTagLength);
            if (tag.Contains(',') || tag.Contains(';')) validation.Add("tags", "printers.tagInvalid");
        }
        return list;
    }

    private sealed class TagComparer : IEqualityComparer<string>
    {
        public static readonly TagComparer Instance = new();

        public bool Equals(string? x, string? y) => NameKey.Of(x) == NameKey.Of(y);

        public int GetHashCode(string obj) => NameKey.Of(obj).GetHashCode(StringComparison.Ordinal);
    }

    private sealed class TagRow
    {
        public string PrinterId { get; set; } = "";
        public string Tag { get; set; } = "";
    }

    private sealed class RefRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? GroupId { get; set; }

        public NamedRef ToRef() => new(Id, Name);
    }

    private sealed class ChangeRow
    {
        public string Id { get; set; } = "";
        public DateTimeOffset At { get; set; }
        public string FromHealth { get; set; } = "";
        public string ToHealth { get; set; } = "";
        public string Reasons { get; set; } = "[]";
        public string? Detail { get; set; }
        public string? Origin { get; set; }
    }
}

/// <summary>Schlagwort mit der Zahl der Drucker.</summary>
public sealed record TagCount
{
    /// <summary>Schlagwort.</summary>
    public string Tag { get; set; } = "";

    /// <summary>Zahl der Drucker.</summary>
    public int Count { get; set; }
}

/// <summary>Drucker für Zählungen.</summary>
internal class CountRow
{
    public string? GroupId { get; set; }
    public string Health { get; set; } = "";
    public bool Enabled { get; set; }
    public bool Held { get; set; }
    public bool Redirected { get; set; }
}
