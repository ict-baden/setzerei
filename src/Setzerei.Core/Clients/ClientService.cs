// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Clients;

/// <summary>Vorgaben für angemeldete Programme (Einstellung <c>clients.programs</c>).</summary>
public sealed record ProgramRules
{
    /// <summary>Älteste erlaubte Version von Plakette, z. B. <c>1.6</c>; leer = jede.</summary>
    public string? MinimumPlakette { get; init; }

    /// <summary>Hinweis für die Personen, etwa wo es die neue Version gibt.</summary>
    public string? Message { get; init; }

    /// <summary>Liest <c>1</c>, <c>1.6</c> oder <c>1.6.0</c>; Zusätze wie <c>-beta</c> zählen nicht.</summary>
    internal static Version? Parse(string? text)
    {
        var parts = (text ?? "").Trim().Split(['-', '+'], 2)[0].Split('.');
        if (parts.Length is 0 or > 4) return null;
        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;
        }
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }
}

/// <summary>Ob Programm und Server zueinander passen.</summary>
public enum ClientFit
{
    /// <summary>Passt.</summary>
    Ok,

    /// <summary>Das Programm muss erneuert werden.</summary>
    ClientTooOld,

    /// <summary>Der Server muss erneuert werden.</summary>
    ServerTooOld,
}

/// <summary>Verträglichkeit. Alle Zahlen gelten unabhängig von der Version der Programme.</summary>
/// <param name="Product">Name des Servers.</param>
/// <param name="ApiVersion">Stand der Schnittstelle; steigt nur bei unverträglichen Änderungen.</param>
/// <param name="MinimumApiVersion">Ältester Stand, mit dem dieser Server noch spricht.</param>
/// <param name="Features">Was dieser Server kann. Unbekannte Einträge übergehen, auf fehlende verzichten.</param>
/// <param name="Fit">Ergebnis für das fragende Programm.</param>
/// <param name="MinimumVersion">Älteste erlaubte Version des fragenden Programms, wenn die Verwaltung eine verlangt.</param>
/// <param name="Message">Hinweis der Verwaltung dazu.</param>
public sealed record ClientCompatibility(string Product, int ApiVersion, int MinimumApiVersion, IReadOnlyList<string> Features, ClientFit Fit, string? MinimumVersion, string? Message);

/// <summary>Was ein angemeldetes Programm über sich und den Server wissen muss.</summary>
public sealed record ClientSession
{
    /// <summary>Angemeldete Person oder angemeldeter API-Zugang.</summary>
    public required PrincipalRef User { get; init; }

    /// <summary>Rechte, soweit ein Programm sie nutzen kann. Rechte an Ordnern stehen im Ordnerbaum.</summary>
    public required IReadOnlyList<string> Permissions { get; init; }

    /// <summary>Version des Servers.</summary>
    public required string ServerVersion { get; init; }

    /// <summary>Version von Plakette, mit der der Server rechnet und zeichnet.</summary>
    public required string PlaketteVersion { get; init; }

    /// <summary>Name des Servers aus den Einstellungen.</summary>
    public required string ServerName { get; init; }

    /// <summary>Umgebung des Servers. Ein Programm soll zeigen, dass es nicht mit der Produktion arbeitet.</summary>
    public required ServerEnvironment Environment { get; init; }

    /// <summary>Regeln der Ablage.</summary>
    public required LibraryInfo Library { get; init; }
}

/// <summary>Zustand des Netzlaufwerks für eine Person.</summary>
public sealed record DriveStatus
{
    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Die Person darf Programme verbinden.</summary>
    public required bool Allowed { get; init; }

    /// <summary>Speichern unter Netzlaufwerk braucht einen Kommentar, den nur der Browser kennt.</summary>
    public required bool CommentRequired { get; init; }

    /// <summary>Zuletzt abgelehnt, neueste zuerst.</summary>
    public required IReadOnlyList<DriveRefusal> Refusals { get; init; }

    /// <summary>Eigene Zwischenstände, die auf das Einchecken warten.</summary>
    public required IReadOnlyList<WaitingFile> Waiting { get; init; }
}

/// <summary>Zwischenstand, der noch keine Fassung ist.</summary>
/// <param name="Id">Datei.</param>
/// <param name="Name">Name.</param>
/// <param name="Path">Pfad.</param>
/// <param name="SavedAt">Zuletzt gespeichert.</param>
/// <param name="Open">Ein Programm hat sie noch geöffnet.</param>
public sealed record WaitingFile(string Id, string Name, string Path, DateTimeOffset SavedAt, bool Open);

/// <summary>Auskünfte für Programme und für die Seite, auf der man sie verbindet.</summary>
internal sealed class ClientService(Db db, LibraryTrees trees, LibraryOverview library, DriveRefusals refusals, ISettings settings, Clock clock)
{
    /// <summary>Ältester Stand der Schnittstelle, den dieser Server noch versteht.</summary>
    public const int MinimumApiVersion = 1;

    private const string Plakette = "plakette";

    private static readonly IReadOnlyList<string> Features = ["changes", "checkOut", "conditions", "deviceSignIn", "expectedRevision", "print", "preview", "reports", "revisions", "watch"];

    /// <summary>
    /// Passen Programm und Server zusammen? Ohne Anmeldung zu beantworten, damit ein Programm vorher weiß, ob es sich lohnt. Die Version des
    /// Servers steht deshalb nicht darin.
    /// </summary>
    public async Task<ClientCompatibility> CompatibilityAsync(string? program, string? version, int? api, CancellationToken ct = default)
    {
        var rules = string.Equals(program, Plakette, StringComparison.OrdinalIgnoreCase) ? await settings.GetAsync<ProgramRules>(ct) : new ProgramRules();
        var minimum = ProgramRules.Parse(rules.MinimumPlakette);
        var fit = api < MinimumApiVersion || (minimum is not null && ProgramRules.Parse(version) is { } own && own < minimum) ? ClientFit.ClientTooOld : api > ProductInfo.ApiVersion ? ClientFit.ServerTooOld : ClientFit.Ok;
        var features = (await settings.GetAsync<DriveSettings>(ct)).Enabled ? [.. Features, "webdav"] : Features;
        return new ClientCompatibility(ProductInfo.Name, ProductInfo.ApiVersion, MinimumApiVersion, features, fit, minimum is null ? null : rules.MinimumPlakette!.Trim(), string.IsNullOrWhiteSpace(rules.Message) ? null : rules.Message);
    }

    public async Task<ClientSession> SessionAsync(IAccess access, CancellationToken ct = default)
    {
        var general = await settings.GetAsync<GeneralSettings>(ct);
        return new ClientSession
        {
            User = access.Actor.ToRef(), Permissions = [.. Permissions.All.Select(p => p.Key).Where(access.Has)], ServerVersion = ProductInfo.Version, PlaketteVersion = ProductInfo.PlaketteVersion, ServerName = general.InstanceName,
            Environment = new ServerEnvironment(general.EnvironmentKind, general.EnvironmentName, general.EnvironmentColor), Library = await library.InfoAsync(access, ct),
        };
    }

    public async Task<DriveStatus> StatusAsync(IAccess access, CancellationToken ct = default)
    {
        var userId = access.Actor.UserId ?? throw SecurityErrors.BrowserOnly.Error();
        var (drive, rules) = (await settings.GetAsync<DriveSettings>(ct), await settings.GetAsync<LibrarySettings>(ct));
        return await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            var rows = await r.QueryAsync<WaitingRow>(
                """
                SELECT f.id, f.name, f.folder_id, c.saved_at, (SELECT COUNT(*) FROM clients_locks k WHERE k.file_id = f.id AND k.expires_at > @now) AS open
                FROM library_checkouts c JOIN library_files f ON f.id = c.file_id WHERE c.owner_id = @userId AND c.saved_at IS NOT NULL AND f.trash_id IS NULL ORDER BY c.saved_at DESC LIMIT 50
                """, new { userId, now = clock.UnixMs });
            return new DriveStatus
            {
                Enabled = drive.Enabled, Allowed = access.Has(Permissions.ClientConnect), CommentRequired = rules.CommentRequired, Refusals = await refusals.ListAsync(r, userId),
                Waiting = [.. rows.Where(w => access.HasFolder(w.FolderId, FolderRight.See)).Select(w => new WaitingFile(w.Id, w.Name, tree.PathOf(w.FolderId, w.Name), w.SavedAt, w.Open > 0))],
            };
        }, ct);
    }

    public Task ClearRefusalsAsync(IAccess access, CancellationToken ct = default) => refusals.ClearAsync(access.Actor.UserId ?? throw SecurityErrors.BrowserOnly.Error(), ct);

    private sealed class WaitingRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? FolderId { get; set; }
        public DateTimeOffset SavedAt { get; set; }
        public long Open { get; set; }
    }
}
