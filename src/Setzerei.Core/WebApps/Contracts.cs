// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.WebApps;

/// <summary>Themen der Ereignisse dieses Moduls.</summary>
public static class WebAppsTopics
{
    /// <summary>Anwendungen: <c>{ id, change: created | updated | members | published | withdrawn | deleted }</c>.</summary>
    public const string Apps = "webapps";

    /// <summary>Arbeitsplätze: <c>{ id, change }</c>.</summary>
    public const string Stations = "webapps.stations";
}

/// <summary>Fehler des Moduls <c>webapps</c> (5000–5099).</summary>
public static class WebAppsErrors
{
    /// <summary>Die Anwendung ist nicht (mehr) veröffentlicht.</summary>
    public static readonly ErrorCode NotPublished = new(409, "SET-5000", "webapps.notPublished");

    /// <summary>Die Anwendung ist an diesem Rechner nicht erlaubt.</summary>
    public static readonly ErrorCode NetworkDenied = new(403, "SET-5001", "webapps.networkDenied");

    /// <summary>Gewählte Datensätze gibt es nicht mehr.</summary>
    public static readonly ErrorCode RecordsGone = new(409, "SET-5002", "webapps.recordsGone");

    /// <summary>Die Anwendung bietet das nicht an (Datensätze, Nachdruck).</summary>
    public static readonly ErrorCode NotOffered = new(409, "SET-5003", "webapps.notOffered");

    /// <summary>Sehr viele Personen bekämen auf einmal Zugang; der Aufrufer muss das bestätigen.</summary>
    public static readonly ErrorCode ConfirmMany = new(409, "SET-5010", "webapps.confirmMany");

    /// <summary>Niemand kann Ordner, Drucker oder Entwürfe freigeben, die er selbst nicht benutzen darf.</summary>
    public static readonly ErrorCode CannotShare = new(403, "SET-5011", "webapps.cannotShare");

    /// <summary>Die Änderung gäbe mehr aus Datenverbindungen frei als bisher; dafür braucht es das Recht an ihnen.</summary>
    public static readonly ErrorCode CannotWidenData = new(403, "SET-5012", "webapps.cannotWidenData");

    /// <summary>Kein zugelassenes Gerät; die Anmeldung mit Kurzcode gibt es nur an Arbeitsplätzen.</summary>
    public static readonly ErrorCode StationUnknown = new(401, "SET-5020", "webapps.stationUnknown");

    /// <summary>Der Einrichtungscode eines Arbeitsplatzes stimmt nicht oder ist abgelaufen.</summary>
    public static readonly ErrorCode PairingInvalid = new(404, "SET-5021", "webapps.pairingInvalid");

    /// <summary>Kurzcode oder Ausweis unbekannt.</summary>
    public static readonly ErrorCode CodeWrong = new(401, "SET-5022", "webapps.codeWrong");

    /// <summary>Der Ausweis gehört schon jemandem.</summary>
    public static readonly ErrorCode BadgeTaken = new(409, "SET-5023", "webapps.badgeTaken");

    /// <summary>Diese Art der Anmeldung ist an dem Arbeitsplatz ausgeschaltet.</summary>
    public static readonly ErrorCode MethodOff = new(403, "SET-5024", "webapps.methodOff");

    /// <summary>Nach zu vielen falschen Eingaben nimmt der Arbeitsplatz eine Zeit lang weder Kurzcode noch Ausweis an.</summary>
    public static readonly ErrorCode CodesLocked = new(429, "SET-5025", "webapps.codesLocked");

    /// <summary>Der Einmal-Link ist verbraucht oder abgelaufen.</summary>
    public static readonly ErrorCode LinkInvalid = new(410, "SET-5030", "webapps.linkInvalid");

    /// <summary>Die Datei ist keine Liste von Berechtigungen.</summary>
    public static readonly ErrorCode FileInvalid = new(422, "SET-5031", "webapps.fileInvalid");
}

/// <summary>Zustand einer Anwendung.</summary>
public enum WebAppState
{
    /// <summary>Noch nie veröffentlicht.</summary>
    Draft,

    /// <summary>Veröffentlicht.</summary>
    Active,

    /// <summary>Zurückgezogen; der letzte Stand ist noch da.</summary>
    Withdrawn,
}

/// <summary>Anwendung in der Liste.</summary>
public record WebAppItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Wozu sie dient; Bediener lesen das mit.</summary>
    public string? Description { get; init; }

    /// <summary>Zustand.</summary>
    public required WebAppState State { get; init; }

    /// <summary>Der Entwurf weicht vom veröffentlichten Stand ab.</summary>
    public required bool Changed { get; init; }

    /// <summary>Zahl der eingetragenen Personen, Gruppen und Rollen.</summary>
    public required int Members { get; init; }

    /// <summary>Verweist auf Vorlagen oder Ordner, die es nicht mehr gibt.</summary>
    public required bool Broken { get; init; }

    /// <summary>Letzte Änderung.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Von wem.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Zuletzt veröffentlicht.</summary>
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Von wem.</summary>
    public PrincipalRef? PublishedBy { get; init; }

    /// <summary>Laufende Nummer der Veröffentlichung; 0 = keine.</summary>
    public required int PublishedNumber { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Anwendung mit allem, was der Verwalter braucht.</summary>
public sealed record WebAppDetail : WebAppItem
{
    /// <summary>Entwurf.</summary>
    public required WebAppDefinition Draft { get; init; }

    /// <summary>Veröffentlichter Stand.</summary>
    public WebAppDefinition? Published { get; init; }

    /// <summary>Berechtigte in ihrer Rangfolge.</summary>
    public required IReadOnlyList<WebAppMember> MemberList { get; init; }

    /// <summary>Namen zu allen Kennungen im Entwurf: Vorlagen, Ordner, Drucker, Gruppen, Verbindungen. Was fehlt, gibt es nicht mehr oder ist dem Betrachter verborgen.</summary>
    public required IReadOnlyDictionary<string, WebAppReference> References { get; init; }

    /// <summary>Hinweise zum Entwurf.</summary>
    public required IReadOnlyList<WebAppHint> Hints { get; init; }
}

/// <summary>Name zu einer Kennung.</summary>
/// <param name="Kind"><c>file</c>, <c>folder</c>, <c>printer</c>, <c>printerGroup</c> oder <c>connection</c>.</param>
/// <param name="Name">Name, bei Vorlagen und Ordnern der Pfad.</param>
/// <param name="Usable">Lässt sich gerade benutzen (veröffentlicht, eingeschaltet).</param>
public sealed record WebAppReference(string Kind, string Name, bool Usable);

/// <summary>Hinweis zu einem Entwurf.</summary>
/// <param name="Severity"><c>error</c> verhindert das Veröffentlichen, <c>warning</c> nicht.</param>
/// <param name="Field">Betroffene Angabe, z. B. <c>fields[2].name</c>.</param>
/// <param name="Text">Text.</param>
public sealed record WebAppHint(string Severity, string Field, LocalizedText Text);

/// <summary>Art eines Berechtigten.</summary>
public enum WebAppMemberKind
{
    /// <summary>Rolle.</summary>
    Role,

    /// <summary>Gruppe.</summary>
    Group,

    /// <summary>Person.</summary>
    User,
}

/// <summary>Eigener Wert eines Berechtigten.</summary>
/// <param name="Name">Name der Variablen.</param>
/// <param name="Value">Wert.</param>
/// <param name="Locked">Die Person kann ihn nicht ändern.</param>
public sealed record WebAppMemberValue(string Name, string Value, bool Locked);

/// <summary>Wer eine Anwendung benutzen darf, mit Abweichungen für ihn.</summary>
public sealed record WebAppMember
{
    /// <summary>Art.</summary>
    public required WebAppMemberKind Kind { get; init; }

    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name; beim Speichern ohne Bedeutung.</summary>
    public string? Name { get; init; }

    /// <summary>Textschlüssel des Namens bei mitgelieferten Rollen.</summary>
    public string? NameKey { get; init; }

    /// <summary>Anmeldename bei Personen.</summary>
    public string? Detail { get; init; }

    /// <summary>Kann sich anmelden bzw. gilt.</summary>
    public bool Active { get; init; } = true;

    /// <summary>Eigene Drucker statt der allgemeinen; leer = wie alle.</summary>
    public IReadOnlyList<string> PrinterIds { get; init; } = [];

    /// <summary>Eigene Werte.</summary>
    public IReadOnlyList<WebAppMemberValue> Values { get; init; } = [];
}

/// <summary>Neue oder geänderte Anwendung; nur angegebene Felder.</summary>
public sealed record WebAppInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Entwurf.</summary>
    public Optional<WebAppDefinition> Draft { get; init; }
}

/// <summary>Alle Berechtigten einer Anwendung.</summary>
public sealed record WebAppMembersInput
{
    /// <summary>Fassung der Anwendung (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Berechtigte; die Reihenfolge ist der Rang unter Gleichartigen.</summary>
    public IReadOnlyList<WebAppMember>? Members { get; init; }

    /// <summary>Auch wenn viele Personen auf einmal Zugang bekommen.</summary>
    public bool Confirmed { get; init; }

    /// <summary>Neu Berechtigte per E-Mail benachrichtigen.</summary>
    public bool Notify { get; init; }
}

/// <summary>Was für eine Person wirklich gilt.</summary>
public sealed record WebAppEffective
{
    /// <summary>Darf die Anwendung öffnen.</summary>
    public required bool Allowed { get; init; }

    /// <summary>Einträge, über die sie berechtigt ist, der stärkste zuerst.</summary>
    public required IReadOnlyList<WebAppMember> Through { get; init; }

    /// <summary>Drucker, auf denen sie drucken kann.</summary>
    public required IReadOnlyList<NamedRef> Printers { get; init; }

    /// <summary>Werte und ihre Herkunft.</summary>
    public required IReadOnlyList<WebAppEffectiveValue> Values { get; init; }
}

/// <summary>Wirksamer Wert.</summary>
/// <param name="Name">Name der Variablen.</param>
/// <param name="Value">Wert.</param>
/// <param name="Locked">Nicht änderbar.</param>
/// <param name="From">Eintrag, von dem er kommt; <c>null</c> = Anwendung.</param>
/// <param name="Overruled">Einträge gleicher Art mit einem anderen Wert, die nicht zum Zug kommen.</param>
public sealed record WebAppEffectiveValue(string Name, string Value, bool Locked, string? From, IReadOnlyList<string> Overruled);

/// <summary>Anwendung aus Sicht einer Person oder Gruppe.</summary>
/// <param name="App">Anwendung.</param>
/// <param name="State">Zustand.</param>
/// <param name="Direct">Selbst eingetragen.</param>
/// <param name="Through">Sonst: über diese Gruppen und Rollen.</param>
public sealed record WebAppAssignment(NamedRef App, WebAppState State, bool Direct, IReadOnlyList<string> Through);

/// <summary>Anwendungen einer Person oder Gruppe setzen.</summary>
public sealed record WebAppAssignInput
{
    /// <summary>Anwendungen, in denen sie selbst eingetragen sein soll.</summary>
    public IReadOnlyList<string>? AppIds { get; init; }

    /// <summary>Auch wenn viele Personen auf einmal Zugang bekommen.</summary>
    public bool Confirmed { get; init; }
}

/// <summary>Zeile von <c>webapps_apps</c>.</summary>
internal sealed record AppRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool Enabled { get; set; }
    public string Draft { get; set; } = "{}";
    public string? Published { get; set; }
    public string AssetFolders { get; set; } = "[]";
    public int PublishedNumber { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? PublishedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
    public int Version { get; set; }
    public int MemberCount { get; set; }

    public WebAppState State => Published is null ? WebAppState.Draft : Enabled ? WebAppState.Active : WebAppState.Withdrawn;

    public WebAppDefinition DraftDefinition => SetzereiJson.Read<WebAppDefinition>(Draft) ?? new();

    public WebAppDefinition? PublishedDefinition => SetzereiJson.Read<WebAppDefinition>(Published);

    /// <summary>Zeile oder 404; bei veralteter Fassung 409.</summary>
    public static async Task<AppRow> LoadAsync(DbSession session, string id, int? version = null)
    {
        var app = await session.FirstAsync<AppRow>("SELECT * FROM webapps_apps WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || app.Version == version ? app : throw CommonErrors.Changed.With(("version", app.Version));
    }
}

/// <summary>Zeile von <c>webapps_members</c>.</summary>
internal sealed record MemberRow
{
    public string AppId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string MemberId { get; set; } = "";
    public int Position { get; set; }
    public string PrinterIds { get; set; } = "[]";
    public string FieldValues { get; set; } = "[]";

    public WebAppMemberKind MemberKind => EnumText.Parse<WebAppMemberKind>(Kind);

    public IReadOnlyList<string> Printers => SetzereiJson.ReadList(PrinterIds);

    public IReadOnlyList<WebAppMemberValue> Values => SetzereiJson.Read<WebAppMemberValue[]>(FieldValues) ?? [];

    /// <summary>Einträge einer Anwendung, der stärkste zuerst: Person vor Gruppe vor Rolle, unter Gleichen der obere.</summary>
    public static IReadOnlyList<MemberRow> Ranked(IEnumerable<MemberRow> rows) => [.. rows.OrderByDescending(m => m.MemberKind).ThenBy(m => m.Position)];
}
