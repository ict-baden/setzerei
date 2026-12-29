// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Security;

/// <summary>Rechte an einem Ordner der Ablage. Höhere schließen ihre Voraussetzungen ein, siehe <see cref="RightsCatalog"/>.</summary>
public enum FolderRight
{
    /// <summary>Ordner und Namen der Dateien sehen.</summary>
    See,

    /// <summary>Veröffentlichte Fassungen öffnen und herunterladen.</summary>
    Read,

    /// <summary>Auch Entwürfe und alle Revisionen lesen.</summary>
    ReadDrafts,

    /// <summary>Anlegen, ändern, auschecken, verschieben.</summary>
    Write,

    /// <summary>In den Papierkorb legen.</summary>
    Delete,

    /// <summary>Vorlagen dieses Ordners drucken.</summary>
    Print,

    /// <summary>Freigabeablauf wählen, fremde Sperren lösen, stilllegen, Ordnereinstellungen.</summary>
    Manage,
}

/// <summary>Rechte an einer Druckergruppe.</summary>
public enum PrinterRight
{
    /// <summary>Drucker und ihren Zustand sehen.</summary>
    See,

    /// <summary>Auf ihnen drucken.</summary>
    Print,

    /// <summary>Fremde Aufträge sehen und steuern.</summary>
    Jobs,

    /// <summary>Warteschlange anhalten, fortsetzen, umleiten.</summary>
    Control,

    /// <summary>Drucker anlegen, ändern, löschen.</summary>
    Manage,
}

/// <summary>Bäume, an denen Rechte mit Vererbung hängen.</summary>
public enum HierarchyKind
{
    /// <summary>Ordner der Ablage (Modul <c>library</c>).</summary>
    Folder,

    /// <summary>Druckergruppen (Modul <c>printers</c>).</summary>
    PrinterGroup,
}

/// <summary>Knoten eines Baums.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="ParentId">Übergeordneter Knoten, <c>null</c> direkt unter der Wurzel.</param>
/// <param name="Name">Name.</param>
public sealed record HierarchyNode(string Id, string? ParentId, string Name);

/// <summary>
/// Liefert einen Baum für die Rechteprüfung; <c>library</c> und <c>printers</c> melden je eine Umsetzung als Dienst an.
/// Jede Änderung am Baum (anlegen, verschieben, löschen, umbenennen) erhöht in derselben Transaktion den Stand
/// <see cref="HierarchyStamps.Of"/> über <see cref="IStamps.BumpAsync"/>, sonst rechnen die Rechte mit dem alten Baum.
/// </summary>
public interface IHierarchySource
{
    /// <summary>Welcher Baum.</summary>
    HierarchyKind Kind { get; }

    /// <summary>Alle Knoten.</summary>
    Task<IReadOnlyList<HierarchyNode>> LoadAsync(DbSession session);
}

/// <summary>Namen der Stände für die Bäume.</summary>
public static class HierarchyStamps
{
    /// <summary>Stand des Ordnerbaums.</summary>
    public const string Folders = "library.folders";

    /// <summary>Stand der Druckergruppen.</summary>
    public const string PrinterGroups = "printers.groups";

    /// <summary>Stand zu einem Baum.</summary>
    public static string Of(HierarchyKind kind) => kind == HierarchyKind.Folder ? Folders : PrinterGroups;
}

/// <summary>Ziele, für die ein Recht gilt – zum Einschränken von Abfragen.</summary>
/// <param name="All">Gilt überall, auch an der Wurzel bzw. ohne Gruppe; keine Einschränkung nötig.</param>
/// <param name="Root">Gilt an der Wurzel bzw. für Drucker ohne Gruppe.</param>
/// <param name="Ids">Knoten, für die es gilt (bei <paramref name="All"/> leer).</param>
public sealed record RightScope(bool All, bool Root, IReadOnlyList<string> Ids)
{
    /// <summary>
    /// Bedingung für eine Spalte und zugehöriger Parameterwert: <c>var (sql, ids) = scope.Sql("p.group_id", "groups");</c>
    /// dann <c>… WHERE {sql}</c> mit <c>new { groups = ids }</c>.
    /// </summary>
    public (string Condition, string Value) Sql(string column, string parameter) => All
        ? ("1 = 1", "[]")
        : (Root ? $"({column} IS NULL OR {column} {{IN {parameter}}})" : $"{column} {{IN {parameter}}}", JsonList.Of(Ids));
}

/// <summary>Wo eine einzelne Rolle ein Recht gibt.</summary>
/// <param name="Scope">Ordner mit diesem Recht.</param>
/// <param name="Own">Ordner mit einer eigenen Regel; sie erben nicht.</param>
public sealed record RoleScope(RightScope Scope, IReadOnlyList<string> Own);

/// <summary>
/// Rechte des Handelnden für eine Anfrage oder einen Vorgang. Jeder Dienst in Core nimmt sie als Parameter und prüft selbst.
/// Was jemand nicht sehen darf, gibt es für ihn nicht (404), sonst fehlt ein Recht (403).
/// </summary>
public interface IAccess
{
    /// <summary>Wer handelt.</summary>
    Actor Actor { get; }

    /// <summary>Hat alle Rechte (Administrator oder der Server selbst).</summary>
    bool IsAdministrator { get; }

    /// <summary>Wirksame Rollen, z. B. für Übergänge der Freigabe.</summary>
    IReadOnlyList<string> RoleIds { get; }

    /// <summary>Aktive Gruppen des Benutzers, z. B. für Webanwendungen.</summary>
    IReadOnlyList<string> GroupIds { get; }

    /// <summary>Hat ein allgemeines Recht aus <see cref="Permissions"/>.</summary>
    bool Has(string permission);

    /// <summary>Hat ein Recht an einem Ordner; <c>null</c> ist die Wurzel der Ablage. Unbekannte Ordner: nein.</summary>
    bool HasFolder(string? folderId, FolderRight right);

    /// <summary>Hat ein Recht an einer Druckergruppe; <c>null</c> steht für Drucker ohne Gruppe. Unbekannte Gruppen: nein.</summary>
    bool HasPrinterGroup(string? groupId, PrinterRight right);

    /// <summary>Wirft 403, wenn das Recht fehlt.</summary>
    void Require(string permission);

    /// <summary>Wirft 404, wenn der Ordner nicht sichtbar ist, und 403, wenn nur das Recht fehlt.</summary>
    void RequireFolder(string? folderId, FolderRight right);

    /// <summary>Wirft 404, wenn die Gruppe nicht sichtbar ist, und 403, wenn nur das Recht fehlt.</summary>
    void RequirePrinterGroup(string? groupId, PrinterRight right);

    /// <summary>Alle Ordner, an denen das Recht gilt.</summary>
    RightScope Folders(FolderRight right);

    /// <summary>
    /// Dasselbe je Rolle, mit den Ordnern, für die sie eine eigene Regel hat. Nur so lässt sich sagen, was an einem Ort galt, an dem ein Ordner
    /// nicht mehr liegt. Leer, wenn der Handelnde keine Rollen hat.
    /// </summary>
    IReadOnlyList<RoleScope> FoldersByRole(FolderRight right) => [];

    /// <summary>Alle Druckergruppen, an denen das Recht gilt.</summary>
    RightScope PrinterGroups(PrinterRight right);

    /// <summary>
    /// Der Ordner ist nur ein Durchgang: selbst nicht sichtbar, aber darunter liegt ein sichtbarer. Er wird mit Namen gezeigt, sein Inhalt nicht.
    /// </summary>
    bool IsPassage(string folderId);
}

/// <summary>Rechte außerhalb einer Anfrage: für Aufgaben, Automatik und Zeitgesteuertes.</summary>
public interface IAccessFactory
{
    /// <summary>Der Server selbst, mit allen Rechten. <paramref name="name"/> steht als Handelnder im Verlauf.</summary>
    IAccess System(string name = ProductInfo.Name);

    /// <summary>Aktuelle Rechte eines Benutzers; <c>null</c>, wenn es ihn nicht gibt oder er gesperrt ist.</summary>
    Task<IAccess?> ForUserAsync(string userId, CancellationToken ct = default);

    /// <summary>Aktuelle Rechte eines API-Zugangs; <c>null</c>, wenn es ihn nicht gibt, er gesperrt oder abgelaufen ist.</summary>
    Task<IAccess?> ForApiClientAsync(string apiClientId, CancellationToken ct = default);

    /// <summary>
    /// Rechte dessen, der etwas veranlasst hat, das der Server jetzt ausführt, in einer laufenden Sitzung und so, wie sie diese sieht;
    /// <c>null</c>, wenn es ihn nicht mehr gibt oder er gesperrt ist. Für den Server selbst wie <see cref="System"/>.
    /// </summary>
    Task<IAccess?> ForAsync(DbSession session, PrincipalRef who);
}

/// <summary>Pflege der Rechte durch andere Module.</summary>
public interface IRightsMaintenance
{
    /// <summary>Entfernt Ausnahmen für endgültig gelöschte Ordner oder Gruppen.</summary>
    Task TargetsDeletedAsync(DbTx tx, HierarchyKind kind, IReadOnlyCollection<string> ids);
}

/// <summary>Verschlüsselt Geheimnisse (AES-256-GCM mit dem Hauptschlüssel des Servers).</summary>
public interface ISecretProtector
{
    /// <summary>Verschlüsselt. <paramref name="purpose"/> bindet das Ergebnis an seinen Verwendungsort, z. B. <c>settings.operations.mail</c>.</summary>
    string Protect(string purpose, string plain);

    /// <summary>Entschlüsselt; wirft <see cref="ApiException"/> SET-7020, wenn der Hauptschlüssel nicht passt oder der Wert verändert wurde.</summary>
    string Unprotect(string purpose, string cipher);

    /// <summary>Wurde mit dem jetzigen Hauptschlüssel verschlüsselt.</summary>
    bool IsCurrent(string cipher);
}

/// <summary>Eine Person oder Gruppe für Auswahl, Mails und Anzeige.</summary>
public sealed record PrincipalInfo(string Id, ActorKind Kind, string Name, string? Detail, string? Email, bool Active)
{
    /// <summary>Ist eine Gruppe (sonst <see cref="Kind"/>).</summary>
    public bool IsGroup { get; init; }

    /// <summary>Sprache für Mails, falls gewählt.</summary>
    public string? Language { get; init; }
}

/// <summary>Verzeichnis der Konten, Gruppen und Rollen für andere Module.</summary>
public interface IPrincipalDirectory
{
    /// <summary>Angaben zu Benutzern und Gruppen; Unbekannte fehlen im Ergebnis.</summary>
    Task<IReadOnlyDictionary<string, PrincipalInfo>> GetAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>Aktive Benutzer mit einer der Rollen, direkt oder über Gruppen.</summary>
    Task<IReadOnlyList<PrincipalInfo>> UsersInRolesAsync(IReadOnlyCollection<string> roleIds, CancellationToken ct = default);

    /// <summary>Aktive Mitglieder von Gruppen.</summary>
    Task<IReadOnlyList<PrincipalInfo>> UsersInGroupsAsync(IReadOnlyCollection<string> groupIds, CancellationToken ct = default);

    /// <summary>Namen von Rollen; Unbekannte fehlen im Ergebnis.</summary>
    Task<IReadOnlyDictionary<string, RoleRef>> RolesAsync(IReadOnlyCollection<string> roleIds, CancellationToken ct = default);
}

/// <summary>Verweis auf eine Rolle; <paramref name="NameKey"/> ist bei unveränderten mitgelieferten Rollen der Textschlüssel des Namens.</summary>
public sealed record RoleRef(string Id, string Name, string? NameKey);

/// <summary>Erneute Anmeldung für Unterschriften und besonders heikle Vorgänge.</summary>
public interface IReauthentication
{
    /// <summary>
    /// Prüft das Kennwort des Handelnden noch einmal, mit denselben Sperren wie die Anmeldung. Wirft 401
    /// <c>security.invalidCredentials</c>, 429 oder 409 <c>security.reauthenticationUnsupported</c> (API-Zugang, externe Anmeldung ohne Kennwort).
    /// </summary>
    Task ConfirmAsync(IAccess access, string password, CancellationToken ct = default);

    /// <summary>Wie sich der Handelnde noch einmal ausweisen kann.</summary>
    Task<ReauthenticationMethod> MethodAsync(IAccess access, CancellationToken ct = default) => Task.FromResult(ReauthenticationMethod.Password);

    /// <summary>
    /// Prüft den Nachweis: das Kennwort oder die Bestätigung einer eben beim Anbieter wiederholten Anmeldung. Eine Bestätigung gilt fünf
    /// Minuten, nur für dieses Konto und nur einmal.
    /// </summary>
    Task ConfirmAsync(IAccess access, ReauthenticationProof proof, CancellationToken ct = default) => ConfirmAsync(access, proof.Password ?? "", ct);
}

/// <summary>Weg der erneuten Anmeldung.</summary>
public enum ReauthenticationMethod
{
    /// <summary>Kennwort eingeben (eigene Konten und Verzeichnis).</summary>
    Password,

    /// <summary>Beim Anbieter noch einmal anmelden (OpenID Connect).</summary>
    Redirect,

    /// <summary>Geht mit diesem Zugang nicht, z. B. mit einem API-Schlüssel.</summary>
    None,
}

/// <summary>Nachweis einer erneuten Anmeldung.</summary>
/// <param name="Password">Kennwort.</param>
/// <param name="Confirmation">Bestätigung aus der Anmeldung beim Anbieter; der Browser hält sie in einem Cookie.</param>
public sealed record ReauthenticationProof(string? Password, string? Confirmation);

/// <summary>Art eines Anmeldeanbieters.</summary>
public enum LoginProviderKind
{
    /// <summary>Name und Kennwort werden hier eingegeben und beim Anbieter geprüft (LDAP).</summary>
    Password,

    /// <summary>Anmeldung auf der Seite des Anbieters mit Rücksprung (OpenID Connect).</summary>
    Redirect,
}

/// <summary>Ein Anmeldeanbieter außerhalb der eigenen Konten.</summary>
public interface ILoginProvider
{
    /// <summary>Kennung; steht als <c>source</c> an den Konten und darf sich nie ändern.</summary>
    string Id { get; }

    /// <summary>Anzeigename auf der Anmeldeseite.</summary>
    string Name { get; }

    /// <summary>Art.</summary>
    LoginProviderKind Kind { get; }
}

/// <summary>Anbieter mit Eingabe von Name und Kennwort.</summary>
public interface IPasswordLoginProvider : ILoginProvider
{
    /// <summary>Prüft die Anmeldung; <c>null</c> bei falschen Daten. Bei Störungen <see cref="SecurityErrors.ProviderUnavailable"/> werfen.</summary>
    Task<ExternalIdentity?> AuthenticateAsync(string userName, string password, CancellationToken ct);
}

/// <summary>Anbieter mit eigener Anmeldeseite.</summary>
public interface IRedirectLoginProvider : ILoginProvider
{
    /// <summary>Beginnt die Anmeldung: Adresse der Anmeldeseite und Zustand, den der Host verschlüsselt im Cookie hält.</summary>
    Task<RedirectStart> StartAsync(Uri callback, CancellationToken ct);

    /// <summary>Wie <see cref="StartAsync(Uri, CancellationToken)"/>; mit <paramref name="fresh"/> muss sich die Person beim Anbieter neu ausweisen, auch wenn sie dort noch angemeldet ist.</summary>
    Task<RedirectStart> StartAsync(Uri callback, bool fresh, CancellationToken ct) => StartAsync(callback, ct);

    /// <summary>Schließt die Anmeldung mit den Werten des Rücksprungs und dem Zustand aus <see cref="StartAsync(Uri, CancellationToken)"/> ab.</summary>
    Task<ExternalIdentity> CompleteAsync(Uri callback, IReadOnlyDictionary<string, string> query, string state, CancellationToken ct);
}

/// <summary>Anbieter, bei dem sich eine Person auch abmelden kann.</summary>
public interface ISignOutProvider : ILoginProvider
{
    /// <summary>Adresse zum Abmelden beim Anbieter; <c>null</c>, wenn es keine gibt oder es nicht gewünscht ist.</summary>
    /// <param name="hint">Hinweis aus <see cref="ExternalIdentity.SignOutHint"/>.</param>
    /// <param name="returnTo">Adresse, zu der der Anbieter danach zurückschickt.</param>
    /// <param name="ct">Abbruch.</param>
    Task<Uri?> SignOutAsync(string? hint, Uri returnTo, CancellationToken ct);
}

/// <summary>Beginn einer Anmeldung mit Rücksprung.</summary>
public sealed record RedirectStart(Uri Address, string State);

/// <summary>Liefert die eingeschalteten Anbieter. Die Umsetzungen für LDAP und OpenID Connect melden sich so an.</summary>
public interface ILoginProviderSource
{
    /// <summary>Zurzeit eingeschaltete Anbieter.</summary>
    Task<IReadOnlyList<ILoginProvider>> GetAsync(CancellationToken ct);
}

/// <summary>Vom Anbieter bestätigte Person.</summary>
public sealed record ExternalIdentity
{
    /// <summary>Anbieter (<see cref="ILoginProvider.Id"/>).</summary>
    public required string ProviderId { get; init; }

    /// <summary>Unveränderliche Kennung beim Anbieter (SID, objectGUID, Aussteller + sub) – nie die E-Mail.</summary>
    public required string Subject { get; init; }

    /// <summary>Anmeldename.</summary>
    public required string UserName { get; init; }

    /// <summary>Anzeigename.</summary>
    public string? DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public string? Email { get; init; }

    /// <summary>Unveränderliche Kennungen aller Gruppen beim Anbieter; daraus folgen die Mitgliedschaften in Gruppen dieses Anbieters.</summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>Konto anlegen, wenn es noch keins gibt.</summary>
    public bool CreateUser { get; init; }

    /// <summary>Rollen für ein neu angelegtes Konto.</summary>
    public IReadOnlyList<string> InitialRoleIds { get; init; } = [];

    /// <summary>Wann sich die Person beim Anbieter zuletzt ausgewiesen hat, wenn er es nennt.</summary>
    public DateTimeOffset? AuthenticatedAt { get; init; }

    /// <summary>Was der Anbieter beim Abmelden sehen will (OpenID Connect: das ID-Token). Wird verschlüsselt mit der Sitzung gespeichert.</summary>
    public string? SignOutHint { get; init; }
}

/// <summary>Fehler des Moduls <c>security</c> (1010, 1012, 1014, 1020–1059).</summary>
public static class SecurityErrors
{
    /// <summary>Nicht angemeldet oder Sitzung beendet.</summary>
    public static readonly ErrorCode SignInRequired = new(401, "SET-1010", "security.signInRequired");

    /// <summary>Erst das Kennwort ändern.</summary>
    public static readonly ErrorCode PasswordChangeRequired = new(403, "SET-1012", "security.passwordChangeRequired");

    /// <summary>Anmeldung abgelehnt; der Grund wird nicht verraten.</summary>
    public static readonly ErrorCode InvalidCredentials = new(401, "SET-1014", "security.invalidCredentials");

    /// <summary>Einrichtungscode falsch.</summary>
    public static readonly ErrorCode SetupCodeWrong = new(403, "SET-1020", "security.setupCodeWrong");

    /// <summary>Server ist schon eingerichtet.</summary>
    public static readonly ErrorCode SetupDone = new(409, "SET-1021", "security.setupDone");

    /// <summary>Betrifft den letzten Administrator.</summary>
    public static readonly ErrorCode LastAdministrator = new(409, "SET-1030", "security.lastAdministrator");

    /// <summary>Mit dem eigenen Konto nicht möglich.</summary>
    public static readonly ErrorCode NotYourself = new(409, "SET-1031", "security.notYourself");

    /// <summary>Rechte vergeben oder Konten ändern, die über die eigenen Rechte hinausgehen.</summary>
    public static readonly ErrorCode CannotGrant = new(403, "SET-1032", "security.cannotGrant");

    /// <summary>Mitgelieferte Rolle kann nicht gelöscht werden.</summary>
    public static readonly ErrorCode RoleBuiltIn = new(409, "SET-1033", "security.roleBuiltIn");

    /// <summary>Die Administratorrolle ist fest.</summary>
    public static readonly ErrorCode AdministratorFixed = new(409, "SET-1034", "security.administratorFixed");

    /// <summary>Konto wird bei einem Anbieter gepflegt.</summary>
    public static readonly ErrorCode ExternalAccount = new(409, "SET-1035", "security.externalAccount");

    /// <summary>Mitglieder dieser Gruppe pflegt der Anbieter.</summary>
    public static readonly ErrorCode ExternalGroup = new(409, "SET-1036", "security.externalGroup");

    /// <summary>API-Schlüssel ungültig, abgelaufen, gesperrt oder von einer nicht zugelassenen Adresse.</summary>
    public static readonly ErrorCode ApiKeyInvalid = new(401, "SET-1040", "security.apiKeyInvalid");

    /// <summary>Zu viele Schlüssel an einem Zugang.</summary>
    public static readonly ErrorCode TooManyKeys = new(409, "SET-1041", "security.tooManyKeys");

    /// <summary>Jemand hat die Anmeldung des Programms abgelehnt.</summary>
    public static readonly ErrorCode ProgramDenied = new(403, "SET-1042", "security.programDenied");

    /// <summary>Die Anmeldung des Programms wurde nicht rechtzeitig bestätigt.</summary>
    public static readonly ErrorCode ProgramExpired = new(410, "SET-1043", "security.programExpired");

    /// <summary>Der Zugang des Programms gilt nicht mehr; es muss sich neu anmelden.</summary>
    public static readonly ErrorCode ProgramSignInRequired = new(401, "SET-1044", "security.programSignInRequired");

    /// <summary>Kein Programm wartet mit diesem Code.</summary>
    public static readonly ErrorCode ProgramCodeUnknown = new(404, "SET-1045", "security.programCodeUnknown");

    /// <summary>Programme dürfen sich nicht anmelden.</summary>
    public static readonly ErrorCode ProgramsDisabled = new(403, "SET-1046", "security.programsDisabled");

    /// <summary>Anmeldeanbieter nicht erreichbar.</summary>
    public static readonly ErrorCode ProviderUnavailable = new(503, "SET-1050", "security.providerUnavailable");

    /// <summary>Anbieter hat bestätigt, aber es gibt hier kein Konto.</summary>
    public static readonly ErrorCode NoAccount = new(403, "SET-1051", "security.noAccount");

    /// <summary>Name gehört schon einem Konto anderer Herkunft.</summary>
    public static readonly ErrorCode AccountConflict = new(409, "SET-1052", "security.accountConflict");

    /// <summary>Erneute Anmeldung geht mit diesem Zugang nicht.</summary>
    public static readonly ErrorCode ReauthenticationUnsupported = new(409, "SET-1053", "security.reauthenticationUnsupported");

    /// <summary>Anmeldung beim Anbieter abgebrochen oder abgelaufen.</summary>
    public static readonly ErrorCode ExternalSignInFailed = new(400, "SET-1054", "security.externalSignInFailed");

    /// <summary>Anfrage kommt über eine Verbindung, die dafür nicht zulässig ist (nur mit Anmeldung im Browser).</summary>
    public static readonly ErrorCode BrowserOnly = new(409, "SET-1055", "security.browserOnly");

    /// <summary>Der Anbieter nennt die Gruppen nicht, weil es zu viele sind.</summary>
    public static readonly ErrorCode TooManyGroups = new(403, "SET-1056", "security.tooManyGroups");

    /// <summary>Der Abgleich hätte auffällig viele Konten gesperrt und hat deshalb nichts geändert.</summary>
    public static readonly ErrorCode SyncImplausible = new(409, "SET-1057", "security.syncImplausible");

    /// <summary>Das Verzeichnis wird gerade abgeglichen.</summary>
    public static readonly ErrorCode SyncRunning = new(409, "SET-1058", "security.syncRunning");

    /// <summary>Beim Anbieter hat sich zur Bestätigung eine andere Person angemeldet.</summary>
    public static readonly ErrorCode OtherIdentity = new(403, "SET-1047", "security.otherIdentity");

    /// <summary>Name oder Schlüssel eines Gerätezugangs stimmen nicht, oder er gilt nicht mehr.</summary>
    public static readonly ErrorCode DeviceKeyInvalid = new(401, "SET-1048", "security.deviceKeyInvalid");

    /// <summary>Die Person hat schon so viele Gerätezugänge wie erlaubt.</summary>
    public static readonly ErrorCode TooManyDevices = new(409, "SET-1049", "security.tooManyDevices");

    /// <summary>Zum Anbieter gehören noch Konten.</summary>
    public static readonly ErrorCode ProviderInUse = new(409, "SET-1059", "security.providerInUse");

    /// <summary>Die Sitzung eines gemeinsamen Geräts reicht nur für die Druckanwendungen.</summary>
    public static readonly ErrorCode LimitedSession = new(403, "SET-1061", "security.limitedSession");
}
