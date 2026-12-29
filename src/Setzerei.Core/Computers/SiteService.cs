// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Computers;

/// <summary>
/// Standorte: fassen Computer und deren Drucker nach Orten zusammen, Rechte hängen nicht daran. Wer Computer verwaltet, sieht alle Standorte,
/// sonst nur solche mit einem sichtbaren Computer.
/// </summary>
internal sealed class SiteService(Db db, PrinterStatusService status, IAuditLog audit, IEventHub events, Clock clock)
{
    public async Task<IReadOnlyList<SiteItem>> ListAsync(IAccess access, CancellationToken ct = default) => await ItemsAsync(access, null, ct);

    public async Task<SiteItem> GetAsync(IAccess access, string id, CancellationToken ct = default) => (await ItemsAsync(access, id, ct)).FirstOrDefault() ?? throw CommonErrors.NotFound.Error();

    public async Task<SiteItem> CreateAsync(IAccess access, SiteInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersComputers);
        var site = Apply(new Row { Id = Ids.New(), Version = 1 }, input, isNew: true);
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO sites (id, name, name_key, description, address, contact, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Address, @Contact, @now, @by, @now, @by, 1)
                """, new { site.Id, site.Name, nameKey = NameKey.Of(site.Name), site.Description, site.Address, site.Contact, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "site.created", site, Changes(new Row(), site), "created");
        }, ct);
        return await GetAsync(access, site.Id, ct);
    }

    public async Task<SiteItem> UpdateAsync(IAccess access, string id, SiteInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersComputers);
        await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            var site = Apply(old with { }, input, isNew: false);
            var changes = Changes(old, site);
            if (!changes.Any) return;
            await tx.ExecuteOneAsync(
                "UPDATE sites SET name = @Name, name_key = @nameKey, description = @Description, address = @Address, contact = @Contact, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @version",
                new { site.Id, site.Name, nameKey = NameKey.Of(site.Name), site.Description, site.Address, site.Contact, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), version });
            await RecordAsync(tx, access, "site.updated", site, changes, "updated");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    public Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersComputers);
        return db.WriteAsync(async tx =>
        {
            var site = await LoadAsync(tx, id, version);
            var inside = await tx.QueryAsync<ComputerRow>("SELECT * FROM computers WHERE site_id = @id ORDER BY name_key", new { id });
            if (inside.Count > 0)
            {
                var seen = inside.Where(c => access.HasPrinterGroup(c.GroupId, PrinterRight.See)).Select(c => c.Name).Take(10).ToList();
                throw ComputerErrors.SiteInUse.With(("names", string.Join(", ", seen.Count < inside.Count ? seen.Append("…") : seen)), ("count", inside.Count));
            }
            await tx.ExecuteOneAsync("DELETE FROM sites WHERE id = @id", new { id });
            await RecordAsync(tx, access, "site.deleted", site, new AuditChanges(), "deleted");
        }, ct);
    }

    private async Task<IReadOnlyList<SiteItem>> ItemsAsync(IAccess access, string? id, CancellationToken ct)
    {
        var limits = await status.LimitsAsync(ct);
        var (computers, computerGroups) = access.PrinterGroups(PrinterRight.See).Sql("c.group_id", "computerGroups");
        var (printers, printerGroups) = access.PrinterGroups(PrinterRight.See).Sql("p.group_id", "printerGroups");
        var args = new { id, now = clock.UnixMs, computerGroups, printerGroups, nextBefore = limits.NextBefore, checkedBefore = limits.CheckedBefore };
        return await db.ReadAsync(async r =>
        {
            var sites = await r.QueryAsync<Row>($"SELECT * FROM sites{(id is null ? "" : " WHERE id = @id")} ORDER BY name_key", args);
            var states = (await r.QueryAsync<ComputerService.StateRow>($"SELECT c.site_id, {ComputerStore.StateSql} AS state, COUNT(*) AS count FROM computers c WHERE c.site_id IS NOT NULL AND {computers} GROUP BY 1, 2", args)).ToLookup(s => s.SiteId!);
            var devices = (await r.QueryAsync<SitePrinter>(
                $"""
                SELECT c.site_id, p.group_id, {StatusLimits.HealthSql} AS health, p.enabled, p.held, CASE WHEN p.redirect_to_id IS NULL THEN 0 ELSE 1 END AS redirected
                FROM printers p JOIN computers c ON c.id = p.computer_id LEFT JOIN printer_status s ON s.printer_id = p.id WHERE c.site_id IS NOT NULL AND {computers} AND {printers}
                """, args)).ToLookup(p => p.SiteId);
            var all = access.Has(Permissions.PrintersComputers);
            return (IReadOnlyList<SiteItem>)
            [
                .. sites.Where(s => all || states.Contains(s.Id)).Select(s => new SiteItem
                {
                    Id = s.Id, Name = s.Name, Description = s.Description, Address = s.Address, Contact = s.Contact, CreatedAt = s.CreatedAt, Version = s.Version,
                    Computers = ComputerService.Count([.. states[s.Id]]), Printers = PrinterService.Count([.. devices[s.Id]]),
                }),
            ];
        }, ct);
    }

    private static async Task<Row> LoadAsync(DbSession session, string id, int version)
    {
        var site = await session.FirstAsync<Row>("SELECT * FROM sites WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return site.Version == version ? site : throw CommonErrors.Changed.With(("version", site.Version));
    }

    private static Row Apply(Row site, SiteInput input, bool isNew)
    {
        var validation = new Validation();
        if (isNew || input.Name.HasValue) site.Name = validation.Required("name", input.Name.Value, 100);
        if (input.Description.HasValue) site.Description = validation.Text("description", input.Description.Value, 1000, multiline: true);
        if (input.Address.HasValue) site.Address = validation.Text("address", input.Address.Value, 300, multiline: true);
        if (input.Contact.HasValue) site.Contact = validation.Text("contact", input.Contact.Value, 300, multiline: true);
        validation.ThrowIfInvalid();
        return site;
    }

    private static AuditChanges Changes(Row old, Row now) =>
        new AuditChanges().Add("name", old.Name.Length == 0 ? null : old.Name, now.Name).Add("description", old.Description, now.Description).Add("postalAddress", old.Address, now.Address).Add("contact", old.Contact, now.Contact);

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row site, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("printers", action) { Target = new AuditTarget("site", site.Id, site.Name), Changes = changes.Items });
        events.PublishAfter(tx, ComputersModule.Topic, new { type = "site", id = site.Id, change });
    }

    private sealed class SitePrinter : CountRow
    {
        public string SiteId { get; set; } = "";
    }

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string? Address { get; set; }
        public string? Contact { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public int Version { get; set; }
    }
}
