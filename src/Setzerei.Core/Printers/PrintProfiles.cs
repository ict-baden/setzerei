// SPDX-License-Identifier: MIT
using Plakette.Core.Model;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Druckprofil: gemeinsame Druckeinstellungen für mehrere Drucker.</summary>
public record PrintProfileItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Druckersprache, für die das Profil gedacht ist; <c>null</c> = jede.</summary>
    public PrinterLanguage? Language { get; init; }

    /// <summary>Werte.</summary>
    public required PrintSettings Settings { get; init; }

    /// <summary>Zahl der Drucker mit diesem Profil.</summary>
    public required int PrinterCount { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Druckprofil mit den Druckern, die es benutzen.</summary>
public sealed record PrintProfileDetail : PrintProfileItem
{
    /// <summary>Drucker mit diesem Profil, die der Anfragende sehen darf.</summary>
    public required IReadOnlyList<NamedRef> Printers { get; init; }
}

/// <summary>Neues oder geändertes Druckprofil; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record PrintProfileInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Druckersprache.</summary>
    public Optional<PrinterLanguage?> Language { get; init; }

    /// <summary>Alle Werte.</summary>
    public Optional<PrintSettings?> Settings { get; init; }
}

/// <summary>Druckprofile verwalten; lesen darf sie jeder Angemeldete, der sie zum Einstellen von Druckern braucht.</summary>
internal sealed class PrintProfileService(Db db, IAuditLog audit, IEventHub events, Clock clock)
{
    private static readonly ListDefinition Profiles = new ListDefinition("f.*, (SELECT COUNT(*) FROM printers p WHERE p.print_profile_id = f.id) AS printer_count", "printer_profiles f", "f.id")
        .Text("name", "f.name", "f.name_key").Token("language", "f.language").Time("updatedAt", "f.updated_at").Search("f.name", "COALESCE(f.description, '')").DefaultSort("name");

    public async Task<Page<PrintProfileItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        RequireRead(access);
        return (await db.ReadAsync(r => Profiles.PageAsync<Row>(r, query), ct)).Select(Item);
    }

    public async Task<PrintProfileDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        RequireRead(access);
        return await db.ReadAsync(r => DetailAsync(r, access, id), ct);
    }

    public async Task<PrintProfileDetail> CreateAsync(IAccess access, PrintProfileInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManageProfiles);
        var profile = Apply(new Row { Id = Ids.New(), Version = 1 }, input);
        return await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO printer_profiles (id, name, name_key, description, language, settings, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Language, @Settings, @now, @by, @now, @by, 1)
                """, Values(profile, access));
            await RecordAsync(tx, access, "printProfile.created", profile, Describe(new Row(), profile), "created");
            return await DetailAsync(tx, access, profile.Id);
        }, ct);
    }

    public async Task<PrintProfileDetail> UpdateAsync(IAccess access, string id, PrintProfileInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManageProfiles);
        return await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            var profile = Apply(old, input);
            var changes = Describe(old, profile);
            if (changes.Any)
            {
                await tx.ExecuteOneAsync(
                    "UPDATE printer_profiles SET name = @Name, name_key = @nameKey, description = @Description, language = @Language, settings = @Settings, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version",
                    Values(profile, access));
                await RecordAsync(tx, access, "printProfile.updated", profile, changes, "updated");
            }
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    public async Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManageProfiles);
        await db.WriteAsync(async tx =>
        {
            var profile = await LoadAsync(tx, id, version);
            var count = await tx.ScalarAsync<long>("SELECT COUNT(*) FROM printers WHERE print_profile_id = @id", new { id });
            if (count > 0)
            {
                var names = (await UsersAsync(tx, access, id)).Select(p => p.Name).ToList();
                throw PrinterErrors.ProfileInUse.With(("count", count), ("names", string.Join(", ", names.Take(10)) + (count > Math.Min(names.Count, 10) ? " …" : "")));
            }
            await tx.ExecuteOneAsync("DELETE FROM printer_profiles WHERE id = @id", new { id });
            await RecordAsync(tx, access, "printProfile.deleted", profile, new AuditChanges(), "deleted");
        }, ct);
    }

    /// <summary>Unterschiede zweier Sätze von Druckeinstellungen für den Systemverlauf.</summary>
    internal static void Describe(PrintSettings old, PrintSettings now, AuditChanges changes) => changes
        .Add("darkness", old.Darkness, now.Darkness).Add("speedIps", old.SpeedIps, now.SpeedIps).Add("printMode", old.PrintMode, now.PrintMode).Add("topShiftMm", old.TopShiftMm, now.TopShiftMm)
        .Add("leftShiftMm", old.LeftShiftMm, now.LeftShiftMm).Add("rotate180", old.Rotate180, now.Rotate180).Add("mediaType", old.Media, now.Media);

    private static AuditChanges Describe(Row old, Row now)
    {
        var changes = new AuditChanges().Add("name", old.Name.Length == 0 ? null : old.Name, now.Name).Add("description", old.Description, now.Description).Add("printerLanguage", old.Language, now.Language);
        Describe(old.Values, now.Values, changes);
        return changes;
    }

    private static void RequireRead(IAccess access)
    {
        if (access.Actor.Kind == ActorKind.Anonymous) throw SecurityErrors.SignInRequired.Error();
        var scope = access.PrinterGroups(PrinterRight.See);
        if (!scope.All && !scope.Root && scope.Ids.Count == 0) access.Require(Permissions.PrintersManageProfiles);
    }

    private object Values(Row f, IAccess access) => new { f.Id, f.Name, nameKey = NameKey.Of(f.Name), f.Description, f.Language, f.Settings, f.Version, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() };

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var profile = await session.FirstAsync<Row>("SELECT * FROM printer_profiles WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || profile.Version == version ? profile : throw CommonErrors.Changed.With(("version", profile.Version));
    }

    private static Row Apply(Row old, PrintProfileInput input)
    {
        var validation = new Validation();
        var profile = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
            Language = input.Language.HasValue ? input.Language.Value is { } language ? EnumText.Of(language) : null : old.Language,
            Settings = input.Settings.HasValue ? SetzereiJson.Write(PrintSettings.Checked(input.Settings.Value, validation)) : old.Settings,
        };
        if (input.Language.Value is { } wanted && !PrinterCatalog.IsKnown(wanted)) validation.Add("language", "common.unknownValue");
        validation.ThrowIfInvalid();
        return profile;
    }

    private static async Task<IReadOnlyList<NamedRef>> UsersAsync(DbSession session, IAccess access, string id)
    {
        var (condition, groups) = access.PrinterGroups(PrinterRight.See).Sql("p.group_id", "groups");
        return [.. (await session.QueryAsync<Row>($"SELECT p.id, p.name FROM printers p WHERE p.print_profile_id = @id AND {condition} ORDER BY p.name_key", new { id, groups })).Select(p => new NamedRef(p.Id, p.Name))];
    }

    private static async Task<PrintProfileDetail> DetailAsync(DbSession session, IAccess access, string id)
    {
        var profile = await session.FirstAsync<Row>("SELECT f.*, (SELECT COUNT(*) FROM printers p WHERE p.print_profile_id = f.id) AS printer_count FROM printer_profiles f WHERE f.id = @id", new { id })
            ?? throw CommonErrors.NotFound.Error();
        var item = Item(profile);
        return new PrintProfileDetail
        {
            Id = item.Id, Name = item.Name, Description = item.Description, Language = item.Language, Settings = item.Settings, PrinterCount = item.PrinterCount, UpdatedAt = item.UpdatedAt, UpdatedBy = item.UpdatedBy,
            Version = item.Version, Printers = await UsersAsync(session, access, id),
        };
    }

    private static PrintProfileItem Item(Row f) => new()
    {
        Id = f.Id, Name = f.Name, Description = f.Description, Language = f.Language is null ? null : EnumText.Parse<PrinterLanguage>(f.Language), Settings = f.Values, PrinterCount = f.PrinterCount,
        UpdatedAt = f.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(f.UpdatedBy), Version = f.Version,
    };

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row profile, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("printers", action) { Target = new AuditTarget("printProfile", profile.Id, profile.Name), Changes = changes.Items });
        events.PublishAfter(tx, PrintersModule.Topic, new { type = "profile", id = profile.Id, change });
    }

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string? Language { get; set; }
        public string Settings { get; set; } = "{}";
        public int PrinterCount { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public int Version { get; set; }

        public PrintSettings Values => SetzereiJson.Read<PrintSettings>(Settings) ?? new PrintSettings();
    }
}
