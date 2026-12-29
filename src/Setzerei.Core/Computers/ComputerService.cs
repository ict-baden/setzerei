// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Computers;

/// <summary>
/// Computer verwalten. Sehen darf einen Computer, wer seine Druckergruppe sieht; verwalten, wer dazu <see cref="Permissions.PrintersComputers"/>
/// und an der Gruppe <see cref="PrinterRight.Manage"/> hat.
/// </summary>
internal sealed class ComputerService(Db db, PrinterStatusService status, ComputerSignals signals, IStamps stamps, IAuditLog audit, IEventHub events, Clock clock, IServiceProvider services)
{
    // Erst beim Gebrauch auflösen: Das Ereignisprotokoll gehört dem Modul history.
    private readonly Lazy<IEventLog?> _log = new(services.GetService<IEventLog>);

    private const string CodeLetters = "BCDFGHJKLMNPQRSTVWXZ"; // ohne Vokale: keine Wörter, keine Verwechslung mit 0 und 1
    private const int CodeLength = 12; // 20^12: auch in einer Woche mit vielen Adressen nicht zu erraten
    private const int DefaultCodeHours = 1;
    private const int MaxCodeHours = 168;

    private static readonly ListDefinition Computers = new ListDefinition("c.*, s.name AS site_name, g.name AS group_name", "computers c LEFT JOIN sites s ON s.id = c.site_id LEFT JOIN printer_groups g ON g.id = c.group_id", "c.id")
        .Text("name", "c.name", "c.name_key").Text("description", "c.description").Text("machine", "c.machine").Text("agentVersion", "c.agent_version").Text("system", "c.system").Text("siteName", "s.name", "s.name_key").Text("groupName", "g.name", "g.name_key")
        .Token("state", ComputerStore.StateSql).Token("siteId", "c.site_id", sortable: false).Token("groupId", "c.group_id", sortable: false)
        .Time("seenAt", "c.seen_at", nullable: true).Time("createdAt", "c.created_at")
        .Search("c.name", "COALESCE(c.description, '')", "COALESCE(c.machine, '')", "COALESCE(s.name, '')").DefaultSort("name");

    private static readonly ListDefinition Environment = new ListDefinition(
        "q.*, c.name AS computer_name, c.system, c.inventory_at, s.id AS site_id, s.name AS site_name, p.id AS printer_id, p.name AS printer_name, p.group_id AS printer_group_id",
        "computer_queues q JOIN computers c ON c.id = q.computer_id LEFT JOIN sites s ON s.id = c.site_id LEFT JOIN printers p ON p.address_key = q.computer_id || '/system:' || q.name_key", "q.id")
        .Text("name", "q.name", "q.name_key").Text("driver", "q.driver").Text("driverVersion", "q.driver_version").Text("port", "q.port").Text("model", "q.model").Text("computer", "c.name", "c.name_key")
        .Text("system", "c.system").Text("siteName", "s.name", "s.name_key").Token("computerId", "q.computer_id", sortable: false).Token("siteId", "c.site_id", sortable: false)
        .Flag("known", "(CASE WHEN p.id IS NULL THEN 0 ELSE 1 END)").Time("firstSeenAt", "q.first_seen_at")
        .Search("q.name", "COALESCE(q.driver, '')", "COALESCE(q.driver_version, '')", "COALESCE(q.model, '')", "COALESCE(q.port, '')", "c.name").DefaultSort("driver");

    // ---- Lesen ----

    public async Task<Page<ComputerItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        var limits = await status.LimitsAsync(ct);
        return await db.ReadAsync(async r =>
        {
            var (condition, groups) = Visible(access);
            var now = clock.UnixMs;
            var page = await Computers.PageAsync<ComputerRow>(r, query, condition, new { groups, now });
            var load = await LoadAsync(r, access, [.. page.Items.Select(c => c.Id)], limits);
            return page.Select(c => Item(c, access, load, now));
        }, ct);
    }

    public async Task<ComputerDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        var limits = await status.LimitsAsync(ct);
        return await db.ReadAsync(r => DetailAsync(r, access, id, limits), ct);
    }

    public async Task<ComputerCounts> SummaryAsync(IAccess access, CancellationToken ct = default)
    {
        var (condition, groups) = Visible(access);
        return Count(await db.ReadAsync(r => r.QueryAsync<StateRow>($"SELECT c.site_id, {ComputerStore.StateSql} AS state, COUNT(*) AS count FROM computers c WHERE {condition} GROUP BY 1, 2", new { groups, now = clock.UnixMs }), ct));
    }

    /// <summary>Gemeldete Warteschlangen aller Computer mit Treiber und Fassung, soweit der Handelnde sie sehen darf.</summary>
    public async Task<Page<EnvironmentItem>> EnvironmentAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        var (condition, args) = EnvironmentScope(access);
        return (await db.ReadAsync(r => Environment.PageAsync<QueueRow>(r, query, condition, args), ct)).Select(q => q.ToItem(access));
    }

    /// <summary>Dieselbe Liste für den Export, höchstens <paramref name="max"/>.</summary>
    public async Task<IReadOnlyList<EnvironmentItem>> ExportEnvironmentAsync(IAccess access, ListQuery query, int max, CancellationToken ct = default)
    {
        var (condition, args) = EnvironmentScope(access);
        return await db.SnapshotAsync(async r =>
        {
            var items = new List<EnvironmentItem>();
            await foreach (var row in Environment.StreamAsync<QueueRow>(r, query, condition, args, max)) items.Add(row.ToItem(access));
            return items;
        }, ct);
    }

    /// <summary>Treiber mit ihren Fassungen; gemischte Bestände zuerst.</summary>
    public async Task<IReadOnlyList<DriverUsage>> DriversAsync(IAccess access, CancellationToken ct = default)
    {
        var (condition, args) = EnvironmentScope(access);
        var rows = await db.ReadAsync(r => r.QueryAsync<DriverRow>(
            $"SELECT q.driver, q.driver_version AS version, COUNT(*) AS queues, COUNT(DISTINCT q.computer_id) AS computers FROM computer_queues q JOIN computers c ON c.id = q.computer_id WHERE q.driver IS NOT NULL AND {condition} GROUP BY q.driver, q.driver_version", args), ct);
        return [.. rows.GroupBy(r => r.Driver, StringComparer.OrdinalIgnoreCase)
            .Select(g => new DriverUsage
            {
                Driver = g.First().Driver, Queues = g.Sum(r => r.Queues),
                Versions = [.. g.OrderByDescending(r => r.Queues).ThenBy(r => r.Version, StringComparer.OrdinalIgnoreCase).Select(r => new DriverVersionUsage(r.Version, r.Queues, r.Computers))],
            })
            .OrderByDescending(d => d.Versions.Count > 1).ThenBy(d => d.Driver, StringComparer.OrdinalIgnoreCase)];
    }

    // ---- Ändern ----

    public async Task<ComputerDetail> CreateAsync(IAccess access, ComputerInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersComputers);
        var limits = await status.LimitsAsync(ct);
        return await db.WriteAsync(async tx =>
        {
            var computer = await ApplyAsync(tx, access, null, input);
            await tx.ExecuteAsync(
                """
                INSERT INTO computers (id, name, name_key, description, site_id, group_id, blocked, outdated, epoch, online, offline_reported, seen_until, inventory_wanted, hidden_queues, networks, ports,
                    created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @SiteId, @GroupId, @Blocked, 0, 0, 0, 0, 0, 0, 0, '[]', '[]', @now, @by, @now, @by, 1)
                """, new { computer.Id, computer.Name, nameKey = NameKey.Of(computer.Name), computer.Description, computer.SiteId, computer.GroupId, computer.Blocked, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access.Actor, "computer.created", computer, await ChangesAsync(tx, new ComputerRow(), computer), "created");
            return await DetailAsync(tx, access, computer.Id, limits);
        }, ct);
    }

    public async Task<ComputerDetail> UpdateAsync(IAccess access, string id, ComputerInput input, int version, CancellationToken ct = default)
    {
        var limits = await status.LimitsAsync(ct);
        return await db.WriteAsync(async tx =>
        {
            var old = await LoadToManageAsync(tx, access, id, version);
            var computer = await ApplyAsync(tx, access, old, input);
            var changes = await ChangesAsync(tx, old, computer);
            if (!changes.Any) return await DetailAsync(tx, access, id, limits);
            await tx.ExecuteOneAsync(
                """
                UPDATE computers SET name = @Name, name_key = @nameKey, description = @Description, site_id = @SiteId, group_id = @GroupId, blocked = @Blocked, updated_at = @now, updated_by = @by, version = version + 1
                WHERE id = @Id AND version = @version
                """, new { computer.Id, computer.Name, nameKey = NameKey.Of(computer.Name), computer.Description, computer.SiteId, computer.GroupId, computer.Blocked, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), version });
            if (computer.Blocked && !old.Blocked) await DisconnectAsync(tx, old);
            // Entsperrt wird er wieder erwartet: Kommt er nicht zurück, soll das nach der vollen Frist auffallen.
            if (!computer.Blocked && old.Blocked) await tx.ExecuteAsync("UPDATE computers SET offline_reported = 0, expected_at = @now WHERE id = @Id", new { computer.Id, now = clock.UnixMs });
            await RecordAsync(tx, access.Actor, computer.Blocked != old.Blocked ? computer.Blocked ? "computer.blocked" : "computer.unblocked" : "computer.updated", computer, changes, "updated", old.GroupId);
            return await DetailAsync(tx, access, id, limits);
        }, ct);
    }

    /// <summary>
    /// Löscht einen Computer; sein Schlüssel gilt sofort nicht mehr. Drucker müssen vorher umziehen oder gelöscht sein, und verbunden darf er
    /// nicht mehr sein: Sonst liefe dort ein Agent weiter, von dem hier niemand mehr weiß.
    /// </summary>
    public Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        await stamps.BumpAsync(tx, PrinterService.DirectoryStamp); // damit nicht gleichzeitig ein Drucker dazukommt
        var computer = await LoadToManageAsync(tx, access, id, version);
        var printers = await tx.QueryAsync<PrinterName>("SELECT name, group_id FROM printers WHERE computer_id = @id ORDER BY name_key", new { id });
        if (printers.Count > 0)
        {
            var seen = printers.Where(p => access.HasPrinterGroup(p.GroupId, PrinterRight.See)).Select(p => p.Name).Take(10).ToList();
            throw ComputerErrors.HasPrinters.With(("names", string.Join(", ", seen.Count < printers.Count ? seen.Append("…") : seen)), ("count", printers.Count));
        }
        if (computer.StateAt(clock.UnixMs) == ComputerState.Connected) throw ComputerErrors.StillConnected.With(("computer", computer.Name));
        await RemoveAsync(tx, computer);
        await RecordAsync(tx, access.Actor, "computer.deleted", computer, new AuditChanges(), "deleted");
    }, ct);

    /// <summary>
    /// Entfernt Computer ohne Drucker, von denen seit <paramref name="age"/> nichts zu hören war und an denen seitdem niemand etwas geändert
    /// hat. Wer noch einen offenen Einmalcode hat, bleibt.
    /// </summary>
    public async Task DeleteUnusedAsync(TimeSpan age, CancellationToken ct = default)
    {
        const string Unused = """
            seen_until <= @before AND created_at <= @before AND updated_at <= @before AND expected_at <= @before AND (seen_at IS NULL OR seen_at <= @before) AND NOT EXISTS (SELECT 1 FROM printers p WHERE p.computer_id = computers.id)
                AND NOT EXISTS (SELECT 1 FROM computer_codes k WHERE k.computer_id = computers.id AND k.expires_at > @now)
            """;
        var before = clock.UnixMs - (long)age.TotalMilliseconds;
        foreach (var id in await db.ReadAsync(r => r.QueryAsync<string>($"SELECT id FROM computers WHERE {Unused} ORDER BY id LIMIT 1000", new { before, now = clock.UnixMs }), ct))
        {
            await db.WriteAsync(async tx =>
            {
                await stamps.BumpAsync(tx, PrinterService.DirectoryStamp);
                if (await tx.FirstAsync<ComputerRow>($"SELECT * FROM computers WHERE id = @id AND {Unused}", new { id, before, now = clock.UnixMs }) is not { } computer) return;
                await RemoveAsync(tx, computer);
                await RecordAsync(tx, Actor.System(), "computer.unusedDeleted", computer, new AuditChanges(), "deleted");
            }, ct);
        }
    }

    private async Task RemoveAsync(DbTx tx, ComputerRow computer)
    {
        await ComputerStore.EndOrdersAsync(tx, signals, computer.Id, clock.UnixMs);
        await CalmAsync(tx, computer);
        await tx.ExecuteOneAsync("DELETE FROM computers WHERE id = @Id", new { computer.Id });
        signals.WorkAfter(tx, computer.Id);
    }

    /// <summary>
    /// Neuer Einmalcode, der frühere gilt nicht mehr. Der bisherige Schlüssel des Computers bleibt gültig, bis der Code benutzt wird: Beim
    /// Umzug auf einen anderen Rechner druckt der alte bis zuletzt.
    /// </summary>
    public async Task<ComputerCode> CreateCodeAsync(IAccess access, string id, ComputerCodeRequest input, CancellationToken ct = default)
    {
        var hours = input.Hours ?? DefaultCodeHours;
        var validation = new Validation();
        validation.Range("hours", hours, 1, MaxCodeHours);
        validation.ThrowIfInvalid();
        var code = RandomNumberGenerator.GetString(CodeLetters, CodeLength);
        var expires = clock.Now.AddHours(hours);
        await db.WriteAsync(async tx =>
        {
            var computer = await LoadToManageAsync(tx, access, id, null);
            if (computer.Blocked) throw ComputerErrors.Locked.Error();
            await tx.ExecuteAsync("DELETE FROM computer_codes WHERE computer_id = @id OR expires_at <= @now", new { id, now = clock.UnixMs });
            await tx.ExecuteAsync("INSERT INTO computer_codes (code_hash, computer_id, created_at, expires_at) VALUES (@hash, @id, @now, @expires)", new { hash = SecretKeys.Hash(code), id, now = clock.UnixMs, expires });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("printers", "computer.codeCreated") { Target = TargetOf(computer), Details = new { expiresAt = expires } });
        }, ct);
        return new ComputerCode(string.Join('-', code.Chunk(4).Select(part => new string(part))), expires);
    }

    /// <summary>Bittet den Agenten um eine neue Liste seiner Warteschlangen.</summary>
    public Task RefreshAsync(IAccess access, string id, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var computer = await FindVisibleAsync(tx, access, id);
        if (!SeesInventory(access, computer.GroupId)) access.Require(Permissions.PrintersComputers);
        if (computer.StateAt(clock.UnixMs) != ComputerState.Connected) throw ComputerErrors.Offline.With(("computer", computer.Name));
        await tx.ExecuteAsync("UPDATE computers SET inventory_wanted = 1 WHERE id = @id", new { id });
        signals.WorkAfter(tx, id);
    }, ct);

    public Task<BulkResult> BulkAsync(IAccess access, ComputerBulk input, CancellationToken ct = default)
    {
        var change = input.Action switch
        {
            "block" or "unblock" => new ComputerInput { Blocked = input.Action == "block" },
            "move" => new ComputerInput { GroupId = input.GroupId },
            "assignSite" => new ComputerInput { SiteId = input.SiteId },
            "delete" => null,
            _ => throw BulkInput.UnknownAction(),
        };
        return BulkResult.RunAsync(input.Ids ?? [], async id =>
        {
            if (change is null) await DeleteAsync(access, id, null, ct);
            else await UpdateAsync(access, id, change, await db.ReadAsync(async r => (await FindVisibleAsync(r, access, id)).Version, ct), ct);
        });
    }

    // ---- Für andere Module ----

    /// <summary>Computer, den der Handelnde sehen darf, sonst 404.</summary>
    public static async Task<ComputerRow> FindVisibleAsync(DbSession session, IAccess access, string id) =>
        await ComputerStore.FindAsync(session, id) is { } computer && access.HasPrinterGroup(computer.GroupId, PrinterRight.See) ? computer : throw CommonErrors.NotFound.Error();

    /// <summary>Gemeldete Warteschlangen und Netze zeigt der Server nur, wer Computer oder Drucker verwaltet.</summary>
    public static bool SeesInventory(IAccess access, string? groupId) =>
        (access.Has(Permissions.PrintersComputers) || access.Has(Permissions.PrintersManage)) && access.HasPrinterGroup(groupId, PrinterRight.Manage);

    /// <summary>Name und Standort der Computer, die der Handelnde sehen darf.</summary>
    public static async Task<IReadOnlyDictionary<string, (NamedRef Computer, NamedRef? Site)>> PlacesAsync(DbSession session, IAccess access, IEnumerable<string> ids)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0) return new Dictionary<string, (NamedRef, NamedRef?)>();
        var rows = await session.QueryAsync<ComputerRow>("SELECT c.*, s.name AS site_name FROM computers c LEFT JOIN sites s ON s.id = c.site_id WHERE c.id {IN ids}", new { ids = JsonList.Of(wanted) });
        return rows.Where(c => access.HasPrinterGroup(c.GroupId, PrinterRight.See))
            .ToDictionary(c => c.Id, c => (new NamedRef(c.Id, c.Name), c.SiteId is null ? null : new NamedRef(c.SiteId, c.SiteName ?? "")), StringComparer.Ordinal);
    }

    /// <summary>Alle Computer je Zustand, ohne Rechte zu prüfen.</summary>
    public static async Task<ComputerCounts> CountAllAsync(DbSession session, long now) =>
        Count(await session.QueryAsync<StateRow>($"SELECT {ComputerStore.StateSql} AS state, COUNT(*) AS count FROM computers c GROUP BY 1", new { now }));

    public static ComputerCounts Count(IReadOnlyCollection<StateRow> rows)
    {
        int Of(ComputerState state) => rows.Where(r => r.State == EnumText.Of(state)).Sum(r => r.Count);
        return new ComputerCounts
        {
            Total = rows.Sum(r => r.Count), Connected = Of(ComputerState.Connected), Disconnected = Of(ComputerState.Disconnected), Pending = Of(ComputerState.Pending),
            UpdateRequired = Of(ComputerState.UpdateRequired), Blocked = Of(ComputerState.Blocked),
        };
    }

    public static (string Condition, object Groups) Visible(IAccess access) => access.PrinterGroups(PrinterRight.See).Sql("c.group_id", "groups");

    internal static EventScope Scope(string? groupId) => new() { PrinterGroupId = groupId ?? "" };

    internal static AuditTarget TargetOf(ComputerRow computer) => new("computer", computer.Id, computer.Name);

    // ---- Innen ----

    private static (string Condition, object Args) EnvironmentScope(IAccess access)
    {
        if (!access.Has(Permissions.PrintersManage)) access.Require(Permissions.PrintersComputers);
        var (condition, groups) = access.PrinterGroups(PrinterRight.Manage).Sql("c.group_id", "groups");
        return (condition, new { groups });
    }

    private async Task<ComputerDetail> DetailAsync(DbSession session, IAccess access, string id, StatusLimits limits)
    {
        var now = clock.UnixMs;
        var computer = await session.FirstAsync<ComputerRow>(
            "SELECT c.*, s.name AS site_name, g.name AS group_name FROM computers c LEFT JOIN sites s ON s.id = c.site_id LEFT JOIN printer_groups g ON g.id = c.group_id WHERE c.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        access.RequirePrinterGroup(computer.GroupId, PrinterRight.See);
        var item = Item(computer, access, await LoadAsync(session, access, [id], limits), now);
        var inventory = SeesInventory(access, computer.GroupId);
        var queues = !inventory ? [] : await session.QueryAsync<QueueRow>(
            """
            SELECT q.*, p.id AS printer_id, p.name AS printer_name, p.group_id AS printer_group_id
            FROM computer_queues q LEFT JOIN printers p ON p.address_key = q.computer_id || '/system:' || q.name_key WHERE q.computer_id = @id ORDER BY q.name_key
            """, new { id });
        var code = item.CanManage ? await session.ScalarAsync<long?>("SELECT MAX(expires_at) FROM computer_codes WHERE computer_id = @id AND expires_at > @now", new { id, now }) : null;
        return new ComputerDetail
        {
            Id = item.Id, Name = item.Name, Description = item.Description, Site = item.Site, Group = item.Group, State = item.State, Since = item.Since, SeenAt = item.SeenAt, Machine = item.Machine, System = item.System,
            Address = item.Address, AgentVersion = item.AgentVersion, Printers = item.Printers, PrintersDown = item.PrintersDown, WaitingJobs = item.WaitingJobs, NewQueues = item.NewQueues, CanManage = item.CanManage,
            CanAddPrinters = item.CanAddPrinters, CreatedAt = item.CreatedAt, Version = item.Version,
            EnrolledAt = computer.EnrolledAt, CodeExpiresAt = code is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(code.Value), Queues = [.. queues.Select(q => q.ToQueue(access))],
            HiddenQueues = inventory ? computer.HiddenQueues : 0, QueueProblem = inventory ? computer.QueueProblem : null, Networks = inventory ? SetzereiJson.ReadList(computer.Networks) : [], Ports = inventory ? computer.PortList : [],
            InventoryAt = computer.InventoryAt, CreatedBy = PrincipalRef.FromColumn(computer.CreatedBy), UpdatedAt = computer.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(computer.UpdatedBy),
        };
    }

    private static ComputerItem Item(ComputerRow c, IAccess access, Load load, long now)
    {
        var inventory = SeesInventory(access, c.GroupId);
        var printers = load.Printers[c.Id].ToList();
        return new ComputerItem
        {
            Id = c.Id, Name = c.Name, Description = c.Description, Site = c.SiteId is null ? null : new NamedRef(c.SiteId, c.SiteName ?? ""), Group = c.GroupId is null ? null : new NamedRef(c.GroupId, c.GroupName ?? ""),
            State = c.StateAt(now), Since = c.StateSince, SeenAt = c.SeenAt, Machine = inventory ? c.Machine : null, System = c.System, Address = inventory ? c.Address : null, AgentVersion = c.AgentVersion,
            Printers = printers.Sum(p => p.Count), PrintersDown = printers.Where(p => p.Enabled && p.Health is "offline" or "error").Sum(p => p.Count), WaitingJobs = load.Jobs.GetValueOrDefault(c.Id),
            NewQueues = inventory ? load.NewQueues.GetValueOrDefault(c.Id) : 0, CanManage = access.Has(Permissions.PrintersComputers) && access.HasPrinterGroup(c.GroupId, PrinterRight.Manage),
            CanAddPrinters = access.Has(Permissions.PrintersManage) && access.HasPrinterGroup(c.GroupId, PrinterRight.Manage), CreatedAt = c.CreatedAt, Version = c.Version,
        };
    }

    /// <summary>Drucker, wartende Aufträge und neue Warteschlangen je Computer.</summary>
    private static async Task<Load> LoadAsync(DbSession session, IAccess access, IReadOnlyList<string> ids, StatusLimits limits)
    {
        var (condition, groups) = access.PrinterGroups(PrinterRight.See).Sql("p.group_id", "groups");
        var args = new { ids = JsonList.Of(ids), groups, nextBefore = limits.NextBefore, checkedBefore = limits.CheckedBefore };
        var printers = await session.QueryAsync<PrinterLoad>(
            $"SELECT p.computer_id, p.enabled, {StatusLimits.HealthSql} AS health, COUNT(*) AS count FROM printers p LEFT JOIN printer_status s ON s.printer_id = p.id WHERE p.computer_id {{IN ids}} AND {condition} GROUP BY 1, 2, 3", args);
        var jobs = await session.QueryAsync<CountOf>(
            $"SELECT p.computer_id AS id, COUNT(*) AS count FROM print_jobs j JOIN printers p ON p.id = j.printer_id WHERE j.is_open = 1 AND j.state IN ('queued', 'waiting') AND p.computer_id {{IN ids}} AND {condition} GROUP BY p.computer_id", args);
        var queues = await session.QueryAsync<CountOf>(
            "SELECT q.computer_id AS id, COUNT(*) AS count FROM computer_queues q WHERE q.computer_id {IN ids} AND NOT EXISTS (SELECT 1 FROM printers p WHERE p.address_key = q.computer_id || '/system:' || q.name_key) GROUP BY q.computer_id", args);
        return new Load(printers.ToLookup(p => p.ComputerId, StringComparer.Ordinal), jobs.ToDictionary(j => j.Id, j => j.Count, StringComparer.Ordinal), queues.ToDictionary(q => q.Id, q => q.Count, StringComparer.Ordinal));
    }

    private static async Task<ComputerRow> LoadToManageAsync(DbSession session, IAccess access, string id, int? version)
    {
        var computer = await FindVisibleAsync(session, access, id);
        access.Require(Permissions.PrintersComputers);
        access.RequirePrinterGroup(computer.GroupId, PrinterRight.Manage);
        return version is null || computer.Version == version ? computer : throw CommonErrors.Changed.With(("version", computer.Version));
    }

    private static async Task<ComputerRow> ApplyAsync(DbSession session, IAccess access, ComputerRow? old, ComputerInput input)
    {
        var validation = new Validation();
        var computer = old is null ? new ComputerRow { Id = Ids.New(), Version = 1 } : old with { };
        if (old is null || input.Name.HasValue) computer.Name = validation.Required("name", input.Name.Value, 100);
        if (input.Description.HasValue) computer.Description = validation.Text("description", input.Description.Value, 1000, multiline: true);
        if (input.SiteId.HasValue) computer.SiteId = string.IsNullOrEmpty(input.SiteId.Value) ? null : input.SiteId.Value;
        if (input.GroupId.HasValue) computer.GroupId = string.IsNullOrEmpty(input.GroupId.Value) ? null : input.GroupId.Value;
        if (input.Blocked.HasValue) computer.Blocked = input.Blocked.Value;
        if (computer.SiteId is not null && computer.SiteId != old?.SiteId && await session.ScalarAsync<long>("SELECT COUNT(*) FROM sites WHERE id = @SiteId", new { computer.SiteId }) == 0) validation.Add("siteId", "common.unknownReference");
        if (old is null || old.GroupId != computer.GroupId)
        {
            if (computer.GroupId is not null && (!access.HasPrinterGroup(computer.GroupId, PrinterRight.See) || await session.ScalarAsync<long>("SELECT COUNT(*) FROM printer_groups WHERE id = @GroupId", new { computer.GroupId }) == 0))
                validation.Add("groupId", "common.unknownReference");
            else if (!access.HasPrinterGroup(computer.GroupId, PrinterRight.Manage)) validation.Add("groupId", computer.GroupId is null ? "printers.groupRequired" : "printers.groupForbidden");
        }
        validation.ThrowIfInvalid();
        return computer;
    }

    private async Task DisconnectAsync(DbTx tx, ComputerRow computer)
    {
        var id = computer.Id;
        await CalmAsync(tx, computer);
        await tx.ExecuteAsync("UPDATE computers SET online = 0, offline_reported = 0, seen_until = 0, state_since = CASE WHEN online = 1 THEN @now ELSE state_since END WHERE id = @id", new { id, now = clock.UnixMs });
        await tx.ExecuteAsync("DELETE FROM computer_codes WHERE computer_id = @id", new { id });
        await ComputerStore.EndOrdersAsync(tx, signals, id, clock.UnixMs);
        await ComputerStore.CheckPrintersAsync(tx, id, clock.UnixMs);
        signals.WorkAfter(tx, id);
    }

    /// <summary>Gesperrt oder gelöscht kommt keine Entwarnung mehr: Offene Meldungen über den Computer enden hier.</summary>
    private async Task CalmAsync(DbTx tx, ComputerRow computer)
    {
        if (_log.Value is not { } log) return;
        foreach (var condition in new[] { computer.OfflineReported ? "computer.offline" : null, computer.Outdated ? "computer.outdated" : null }.OfType<string>())
        {
            await log.AppendAsync(tx, new OperationalEvent("computers", "computer.unmonitored", EventSeverity.Info)
            {
                Computer = computer.Name, PrinterGroupId = computer.GroupId, ConditionKey = $"{condition}:{computer.Id}", Resolved = true, Args = AgentService.Args(computer),
            });
        }
    }

    private static async Task<AuditChanges> ChangesAsync(DbSession session, ComputerRow old, ComputerRow now)
    {
        var changes = new AuditChanges().Add("name", old.Name.Length == 0 ? null : old.Name, now.Name).Add("description", old.Description, now.Description).Add("blocked", old.Blocked, now.Blocked);
        if (old.SiteId != now.SiteId) changes.Add("site", await NameAsync("sites", old.SiteId), await NameAsync("sites", now.SiteId));
        if (old.GroupId != now.GroupId) changes.Add("printerGroup", await NameAsync("printer_groups", old.GroupId), await NameAsync("printer_groups", now.GroupId));
        return changes;

        async Task<string?> NameAsync(string table, string? id) => id is null ? null : await session.ScalarAsync<string>($"SELECT name FROM {table} WHERE id = @id", new { id });
    }

    private async Task RecordAsync(DbTx tx, Actor actor, string action, ComputerRow computer, AuditChanges changes, string change, string? oldGroup = null)
    {
        await audit.AppendAsync(tx, actor, new AuditEntry("printers", action) { Target = TargetOf(computer), Changes = changes.Items });
        events.PublishAfter(tx, ComputersModule.Topic, new { type = "computer", id = computer.Id, change }, Scope(computer.GroupId));
        if (change == "updated" && oldGroup != computer.GroupId) events.PublishAfter(tx, ComputersModule.Topic, new { type = "computer", id = computer.Id, change = "moved" }, Scope(oldGroup));
    }

    private sealed record Load(ILookup<string, PrinterLoad> Printers, IReadOnlyDictionary<string, int> Jobs, IReadOnlyDictionary<string, int> NewQueues);

    private sealed class PrinterLoad
    {
        public string ComputerId { get; set; } = "";
        public bool Enabled { get; set; }
        public string Health { get; set; } = "";
        public int Count { get; set; }
    }

    private sealed class CountOf
    {
        public string Id { get; set; } = "";
        public int Count { get; set; }
    }

    private sealed class PrinterName
    {
        public string Name { get; set; } = "";
        public string? GroupId { get; set; }
    }

    /// <summary>Computer je Standort und Zustand.</summary>
    internal sealed class StateRow
    {
        public string? SiteId { get; set; }
        public string State { get; set; } = "";
        public int Count { get; set; }
    }

    private sealed class DriverRow
    {
        public string Driver { get; set; } = "";
        public string? Version { get; set; }
        public int Queues { get; set; }
        public int Computers { get; set; }
    }

    private sealed class QueueRow
    {
        public string Id { get; set; } = "";
        public string ComputerId { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsDefault { get; set; }
        public string? Driver { get; set; }
        public string? DriverVersion { get; set; }
        public string? Port { get; set; }
        public string? Model { get; set; }
        public DateTimeOffset FirstSeenAt { get; set; }
        public string? PrinterId { get; set; }
        public string? PrinterName { get; set; }
        public string? PrinterGroupId { get; set; }
        public string? ComputerName { get; set; }
        public string? System { get; set; }
        public DateTimeOffset? InventoryAt { get; set; }
        public string? SiteId { get; set; }
        public string? SiteName { get; set; }

        public ComputerQueue ToQueue(IAccess access) => new()
        {
            Id = Id, Name = Name, IsDefault = IsDefault, Driver = Driver, DriverVersion = DriverVersion, Port = Port, Model = Model, FirstSeenAt = FirstSeenAt, Known = PrinterId is not null,
            Printer = PrinterId is null || !access.HasPrinterGroup(PrinterGroupId, PrinterRight.See) ? null : new NamedRef(PrinterId, PrinterName ?? ""),
        };

        public EnvironmentItem ToItem(IAccess access) => new()
        {
            Computer = new NamedRef(ComputerId, ComputerName ?? ""), Site = SiteId is null ? null : new NamedRef(SiteId, SiteName ?? ""), System = System, Queue = ToQueue(access), ReportedAt = InventoryAt,
        };
    }
}
