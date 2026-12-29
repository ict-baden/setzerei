// SPDX-License-Identifier: MIT
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Setzerei.Core.Data;

namespace Setzerei.Core.Printers;

/// <summary>Zeile der Tabelle <c>printers</c>.</summary>
internal sealed record PrinterRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Location { get; set; }
    public string? GroupId { get; set; }
    public string Connection { get; set; } = "";
    public string Address { get; set; } = "";
    public string? AddressKey { get; set; }
    public string? ComputerId { get; set; }
    public string? CertificateSha256 { get; set; }
    public string Language { get; set; } = "";
    public string? DeviceProfile { get; set; }
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public int Dpi { get; set; }
    public int Heads { get; set; } = 1;
    public double? HeadWidthMm { get; set; }
    public string Fonts { get; set; } = "[]";
    public bool Enabled { get; set; } = true;
    public bool Held { get; set; }
    public string? RedirectToId { get; set; }
    public string? ControlReason { get; set; }
    public DateTimeOffset? ControlledAt { get; set; }
    public string? ControlledBy { get; set; }
    public bool BlockedAutomation { get; set; }
    public string GroupMode { get; set; } = "failover";
    public string SettingsSource { get; set; } = "label";
    public string Settings { get; set; } = "{}";
    public string? PrintProfileId { get; set; }
    public string? LoadedMedia { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }

    // Nur in Abfragen mit den passenden Verknüpfungen
    public string? GroupName { get; set; }
    public string? ComputerName { get; set; }
    public string? ComputerGroupId { get; set; }
    public string? SiteId { get; set; }
    public string? SiteName { get; set; }
    public string? RedirectName { get; set; }
    public string? RedirectGroupId { get; set; }
    public string? ProfileName { get; set; }
    public string? ProfileSettings { get; set; }
    public int MemberCount { get; set; }
    public string? Health { get; set; }
    public string? Reasons { get; set; }
    public string? Detail { get; set; }
    public string? Origin { get; set; }
    public DateTimeOffset? Since { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
    public long NextCheckAt { get; set; }

    public PrinterConnection Way => EnumText.Parse<PrinterConnection>(Connection);

    public PrinterLanguage Speech => EnumText.Parse<PrinterLanguage>(Language);

    public PrintSettings Own => SetzereiJson.Read<PrintSettings>(Settings) ?? new PrintSettings();

    public PrintSettings Effective => EnumText.Parse<PrinterSettingsSource>(SettingsSource) switch
    {
        PrinterSettingsSource.Own => Own,
        PrinterSettingsSource.Profile => SetzereiJson.Read<PrintSettings>(ProfileSettings) ?? new PrintSettings(),
        _ => new PrintSettings(),
    };

    public StatusRow ToStatus() => new()
    {
        PrinterId = Id, Health = Health ?? "unknown", Reasons = Reasons ?? "[]", Detail = Detail, Origin = Origin, Since = Since, CheckedAt = CheckedAt, NextCheckAt = NextCheckAt, Enabled = Enabled,
    };
}

/// <summary>Liest Drucker aus der Datenbank und übersetzt sie für Druck und Plakette.</summary>
internal sealed class PrinterStore(DataFolder folder)
{
    /// <summary>Ordner für Drucker der Art <see cref="PrinterConnection.File"/>, unter dem Datenordner.</summary>
    public const string FilesFolder = "print-files";

    private const string Select = """
        SELECT p.*, f.name AS profile_name, f.settings AS profile_settings FROM printers p LEFT JOIN printer_profiles f ON f.id = p.print_profile_id
        """;

    public static Task<PrinterRow?> FindAsync(DbSession session, string id) => session.FirstAsync<PrinterRow>($"{Select} WHERE p.id = @id", new { id });

    public static Task<IReadOnlyList<PrinterRow>> QueryAsync(DbSession session, string where, object? args = null) => session.QueryAsync<PrinterRow>($"{Select} WHERE {where} ORDER BY p.name_key", args);

    /// <summary>Mitglieder je Verbund in ihrer Reihenfolge.</summary>
    public static async Task<ILookup<string, string>> MembersAsync(DbSession session, IEnumerable<string> poolIds) => (await session.QueryAsync<Member>(
        "SELECT pool_id, member_id FROM printer_members WHERE pool_id {IN ids} ORDER BY pool_id, position", new { ids = JsonList.Of(poolIds) })).ToLookup(m => m.PoolId, m => m.MemberId, StringComparer.Ordinal);

    public async Task<IReadOnlyList<PrinterInfo>> InfosAsync(DbSession session, IReadOnlyList<PrinterRow> rows)
    {
        var pools = rows.Where(r => r.Way == PrinterConnection.Group).Select(r => r.Id).ToList();
        var members = pools.Count == 0 ? Enumerable.Empty<string>().ToLookup(_ => "", _ => "") : await MembersAsync(session, pools);
        return [.. rows.Select(r => ToInfo(r, [.. members[r.Id]]))];
    }

    /// <summary>Beschreibung für den Druck.</summary>
    public PrinterInfo ToInfo(PrinterRow row, IReadOnlyList<string> members)
    {
        var way = row.Way;
        var address = AddressOf(way, row.Address);
        return new PrinterInfo
        {
            Id = row.Id, Name = row.Name, GroupId = row.GroupId, Connection = way, Address = address, ComputerId = row.ComputerId, CertificateSha256 = row.CertificateSha256, Language = row.Speech, ProfileId = row.DeviceProfile,
            Dpi = row.Dpi, Enabled = row.Enabled, Held = row.Held, RedirectToId = row.RedirectToId, ControlReason = row.ControlReason, ControlledBy = PrincipalRef.FromColumn(row.ControlledBy), ControlledAt = row.ControlledAt,
            BlockedForAutomation = row.BlockedAutomation, MemberIds = members,
            GroupMode = EnumText.Parse<PrinterGroupMode>(row.GroupMode), Settings = row.Effective.ToOverrides(), Definition = Definition(row, address, members), Version = row.Version,
        };
    }

    /// <summary>Beschreibung für Plakette.</summary>
    public PrinterDefinition Definition(PrinterRow row) => Definition(row, AddressOf(row.Way, row.Address), []);

    private static PrinterDefinition Definition(PrinterRow row, string address, IReadOnlyList<string> members)
    {
        var way = row.Way;
        var kind = way switch
        {
            PrinterConnection.System => PrinterKind.System,
            PrinterConnection.File => PrinterKind.File,
            PrinterConnection.Group => PrinterKind.Group,
            _ => PrinterKind.Network,
        };
        // LPR kennt Plakette nicht: Dort zählt nur, wie Druckdaten entstehen, und das hängt an Sprache und Gerätefamilie.
        if (way == PrinterConnection.Lpr) address = PrinterAddress.Parse(way, row.Address)?.Host ?? address;
        return new PrinterDefinition(row.Id, row.Name, kind, address, row.Dpi)
        {
            Language = row.Speech, ProfileId = row.DeviceProfile, CertificateSha256 = way == PrinterConnection.Tls ? row.CertificateSha256 : null, Members = members,
            GroupMode = EnumText.Parse<PrinterGroupMode>(row.GroupMode), Heads = row.Heads, HeadWidthMm = row.HeadWidthMm, Fonts = SetzereiJson.ReadList(row.Fonts),
            LoadedMedia = SetzereiJson.Read<PrinterMedia>(row.LoadedMedia)?.ToPlakette(),
        };
    }

    private string AddressOf(PrinterConnection way, string address) => way == PrinterConnection.File ? folder.Path(Path.Combine(FilesFolder, address)) : address;

    private sealed class Member
    {
        public string PoolId { get; set; } = "";
        public string MemberId { get; set; } = "";
    }
}
