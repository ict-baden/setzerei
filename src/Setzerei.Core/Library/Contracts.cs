// SPDX-License-Identifier: MIT
using Plakette.Core.Data.Databases;
using Plakette.Core.Model;
using Setzerei.Core.Data;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Library;

/// <summary>Wofür eine Vorlage geöffnet wird; entscheidet über Recht und erlaubte Fassung.</summary>
public enum TemplateUse
{
    /// <summary>Drucken: Ordnerrecht <see cref="FolderRight.Print"/>; Entwürfe nur mit <see cref="FolderRight.ReadDrafts"/> und wenn die Freigabe es zulässt.</summary>
    Print,

    /// <summary>Anzeigen: Ordnerrecht <see cref="FolderRight.Read"/>; Entwürfe nur mit <see cref="FolderRight.ReadDrafts"/>.</summary>
    Preview,
}

/// <summary>Art einer Datei der Ablage.</summary>
public enum LibraryFileKind
{
    /// <summary>Etikettenvorlage <c>.plakette</c>.</summary>
    Template,

    /// <summary>Bild.</summary>
    Image,

    /// <summary>Schrift.</summary>
    Font,

    /// <summary>Tabellendaten, z. B. <c>.csv</c>.</summary>
    Data,

    /// <summary>Anderes; nur Ablage.</summary>
    Other,
}

/// <summary>Datei der Ablage, wie andere Module sie sehen.</summary>
public sealed record LibraryFileRef
{
    /// <summary>Kennung; bleibt bei Umbenennen und Verschieben gleich. Diese speichern, nie den Pfad.</summary>
    public required string Id { get; init; }

    /// <summary>Dateiname mit Endung.</summary>
    public required string Name { get; init; }

    /// <summary>Ordner; <c>null</c> ist die Wurzel.</summary>
    public string? FolderId { get; init; }

    /// <summary>Vollständiger Pfad mit <c>/</c>, ohne führenden Schrägstrich, z. B. <c>Versand/Paket.plakette</c>.</summary>
    public required string Path { get; init; }

    /// <summary>Art.</summary>
    public required LibraryFileKind Kind { get; init; }

    /// <summary>Neueste Revision, z. B. <c>1.3</c>.</summary>
    public required string Revision { get; init; }

    /// <summary>Veröffentlichte Revision; ohne Freigabeablauf gleich der neuesten, <c>null</c>, wenn noch nichts veröffentlicht ist.</summary>
    public string? PublishedRevision { get; init; }

    /// <summary>Stillgelegt: nicht druckbar und nur noch für den sichtbar, der auch Entwürfe sehen darf.</summary>
    public bool Retired { get; init; }
}

/// <summary>Eine bestimmte Fassung einer Vorlage mit Inhalt. Vor der Benutzung immer durch <see cref="ITemplateGuard"/> geben.</summary>
public sealed record TemplateFile
{
    /// <summary>Datei.</summary>
    public required LibraryFileRef File { get; init; }

    /// <summary>Kennung der Revision.</summary>
    public required string RevisionId { get; init; }

    /// <summary>Nummer der Revision, z. B. <c>2.0</c>.</summary>
    public required string Revision { get; init; }

    /// <summary>Diese Revision ist die veröffentlichte.</summary>
    public required bool Published { get; init; }

    /// <summary>SHA-256 des Inhalts, zugleich Kennung im <see cref="IContentStore"/>.</summary>
    public required string ContentSha256 { get; init; }

    /// <summary>Fingerabdruck nach den Regeln von Plakette; an ihm hängen Freigaben und Nachdruck.</summary>
    public required string TemplateHash { get; init; }

    /// <summary>Inhalt; nicht verändern, er kann aus einem gemeinsamen Zwischenspeicher stammen.</summary>
    public required byte[] Content { get; init; }
}

/// <summary>
/// Zugang der anderen Module zur Ablage. Nur hierüber kommen Druck, Vorschau, Web-Druck und Automatik an Vorlagen. Was der Handelnde nicht
/// sehen darf, ist <see cref="CommonErrors.NotFound"/>; fehlt nur das Druckrecht, <see cref="CommonErrors.Forbidden"/>.
/// </summary>
public interface ILibrary
{
    /// <summary>
    /// Vorlage samt Inhalt. <paramref name="fileIdOrPath"/> ist eine Kennung oder ein Pfad (ohne Rücksicht auf Groß-/Kleinschreibung, mit <c>/</c>
    /// oder <c>\</c>, Endung darf fehlen). Ohne <paramref name="revision"/> gilt die veröffentlichte Revision, ohne Freigabeablauf die neueste;
    /// <c>latest</c> steht ausdrücklich für die neueste. Stillgelegte Vorlagen lassen sich nicht drucken.
    /// </summary>
    Task<TemplateFile> GetForPrintAsync(IAccess access, string fileIdOrPath, string? revision = null, TemplateUse use = TemplateUse.Print, CancellationToken ct = default);

    /// <summary>
    /// Druckbare Vorlagen des Handelnden (Auswahl, Druck-API). <paramref name="query"/> sucht in Name und Pfad. <paramref name="sort"/> ist
    /// <c>path</c> (Vorgabe) oder <c>name</c>, mit <c>-</c> davor absteigend.
    /// </summary>
    Task<Page<LibraryFileRef>> TemplatesAsync(IAccess access, string? query = null, string? folderId = null, int limit = 100, string? cursor = null, CancellationToken ct = default, string? sort = null);

    /// <summary>Datei nach Kennung oder Pfad; wirft 404, wenn sie fehlt oder nicht sichtbar ist.</summary>
    Task<LibraryFileRef> FindAsync(IAccess access, string fileIdOrPath, CancellationToken ct = default);

    /// <summary>
    /// Eine Revision ohne Rechteprüfung, wie die Freigabe sie braucht – für Aufträge, die nur die Kennung aufheben (Prüfung vor dem Senden,
    /// Nachdruck). Der Ordner ist der heutige der Datei. <c>null</c>, wenn die Datei im Papierkorb liegt oder gelöscht ist; solche Aufträge
    /// werden angehalten.
    /// </summary>
    Task<Approval.RevisionRef?> RevisionAsync(DbSession session, string revisionId);

    /// <summary>
    /// Angaben zu Dateien ohne Rechteprüfung, nur zur Anzeige gespeicherter Verweise; im Papierkorb liegende und gelöschte fehlen. Vor der
    /// Ausgabe an einen Benutzer <see cref="IAccess.HasFolder"/> prüfen.
    /// </summary>
    Task<IReadOnlyDictionary<string, LibraryFileRef>> GetAsync(IReadOnlyCollection<string> fileIds, CancellationToken ct = default);
}

/// <summary>
/// Inhalt von Dateien der Ablage für den Server selbst, ohne Rechteprüfung: Datenverbindungen lesen damit Tabellen, die ein Verwalter
/// ausgewählt hat. Umgesetzt von <c>library</c>.
/// </summary>
public interface ILibraryContent
{
    /// <summary>
    /// Inhalt der gültigen Revision (veröffentlicht, ohne Freigabeablauf die neueste) oder <c>null</c>, wenn die Datei fehlt, im Papierkorb liegt
    /// oder noch nie freigegeben wurde.
    /// </summary>
    Task<LibraryContent?> ReadAsync(string fileId, CancellationToken ct = default);
}

/// <summary>Inhalt einer Datei der Ablage.</summary>
/// <param name="File">Datei.</param>
/// <param name="RevisionId">Gelesene Revision.</param>
/// <param name="Bytes">Inhalt.</param>
public sealed record LibraryContent(LibraryFileRef File, string RevisionId, byte[] Bytes);

/// <summary>Wo Vorlagen etwas verwenden (globale Variable, Datenverbindung); gefragt vor dem Löschen. Umgesetzt von <c>library</c>.</summary>
public interface ILibraryUsage
{
    /// <summary>
    /// Dateien, deren gültige oder neueste Revision auf einen der Namen verweist. <paramref name="kind"/> wie in
    /// <see cref="TemplateDependency"/>, bei Datenverbindungen auch deren Kennung (Vorlagen folgen ihr nach dem Umbenennen); Namen ohne Rücksicht auf Groß-/Kleinschreibung. Ohne Rechteprüfung – vor der Ausgabe filtern.
    /// </summary>
    Task<IReadOnlyList<LibraryFileRef>> OfAsync(string kind, IReadOnlyCollection<string> names, CancellationToken ct = default);
}

/// <summary>Schwere eines Befunds der Vorlagenprüfung.</summary>
public enum TemplateIssueSeverity
{
    /// <summary>Hinweis.</summary>
    Info,

    /// <summary>Druckbar, aber auffällig.</summary>
    Warning,

    /// <summary>Aufbau fehlerhaft: Ablage ja, Druck nein.</summary>
    Error,

    /// <summary>Unzulässiger Zugriff oder Grenze überschritten: wird auch nicht abgelegt.</summary>
    Blocked,
}

/// <summary>Befund der Vorlagenprüfung.</summary>
/// <param name="Severity">Schwere.</param>
/// <param name="Key">Textschlüssel.</param>
/// <param name="Args">Werte für den Text.</param>
/// <param name="ItemId">Betroffenes Objekt der Vorlage.</param>
public sealed record TemplateIssue(TemplateIssueSeverity Severity, string Key, IReadOnlyDictionary<string, object?> Args, string? ItemId = null);

/// <summary>Verweis einer Vorlage auf etwas außerhalb ihrer selbst.</summary>
/// <param name="Kind"><c>file</c> (Datei der Ablage), <c>connection</c> (Datenverbindung), <c>global</c> (globale Variable).</param>
/// <param name="Name">Name, wie er in der Vorlage steht.</param>
/// <param name="TargetId">Gefundenes Ziel oder <c>null</c>.</param>
public sealed record TemplateDependency(string Kind, string Name, string? TargetId);

/// <summary>Ergebnis der Prüfung beim Hochladen.</summary>
public sealed record TemplateReport(IReadOnlyList<TemplateIssue> Issues, IReadOnlyList<TemplateDependency> Dependencies)
{
    /// <summary>
    /// Fingerabdruck der eigenen Druckerbefehle, die Plakette unverändert in die Druckdaten setzt; <c>null</c> = keine. Neue oder geänderte legt
    /// nur ab, wer Druckerbefehle senden darf (<see cref="Permissions.PrintRaw"/>).
    /// </summary>
    public string? PrinterCommands { get; init; }

    /// <summary>Darf nicht abgelegt werden.</summary>
    public bool Blocked => Issues.Any(i => i.Severity == TemplateIssueSeverity.Blocked);
}

/// <summary>Datei der Ablage, auf die eine Vorlage mit festem Pfad verweist, in der Fassung, mit der gedruckt würde.</summary>
/// <param name="Path">Pfad, wie er in der Vorlage steht.</param>
/// <param name="FileId">Datei; <c>null</c>, wenn dort keine liegt.</param>
/// <param name="FolderId">Ihr Ordner; <c>null</c> ist die Wurzel.</param>
/// <param name="Name">Ihr Name.</param>
/// <param name="Revision">Nummer der veröffentlichten Fassung; <c>null</c>, wenn es keine gibt oder die Datei stillgelegt ist.</param>
/// <param name="ContentSha256">Prüfsumme dieser Fassung.</param>
/// <param name="Size">Ihre Größe.</param>
/// <param name="Draft">Nummer einer neueren, noch nicht veröffentlichten Fassung.</param>
public sealed record TemplateFileLink(string Path, string? FileId, string? FolderId, string? Name, string? Revision, string? ContentSha256, long Size, string? Draft);

/// <summary>Pfad, der erst beim Drucken aus Werten entsteht.</summary>
/// <param name="Path">Wie er in der Vorlage steht.</param>
/// <param name="FolderId">Ordner, ab dem er gilt.</param>
public sealed record TemplateValuePath(string Path, string? FolderId);

/// <summary>Was eine Vorlage von außerhalb ihrer selbst holt.</summary>
/// <param name="Files">Dateien mit festem Pfad.</param>
/// <param name="ValuePaths">Pfade aus Werten.</param>
/// <param name="Connections">Namen der Datenverbindungen.</param>
public sealed record TemplateLinks(IReadOnlyList<TemplateFileLink> Files, IReadOnlyList<TemplateValuePath> ValuePaths, IReadOnlyList<string> Connections)
{
    /// <summary>Nichts.</summary>
    public static readonly TemplateLinks None = new([], [], []);
}

/// <summary>
/// Geprüfte Vorlage für genau einen Vorgang: eigene Kopie des Dokuments und die einzigen Zugriffe nach außen, die sie haben darf.
/// Nicht zwischen Aufträgen teilen; nach Gebrauch freigeben (löscht Anmeldedaten von Datenverbindungen aus dem Speicher).
/// </summary>
public sealed class GuardedTemplate : IDisposable
{
    private readonly DatabaseContext? _databases;

    /// <summary>Herkunft.</summary>
    public required TemplateFile Source { get; init; }

    /// <summary>Eigene Kopie; darf verändert werden. Bilder aus der Ablage sind schon eingesetzt, kein Pfad zeigt mehr ins Dateisystem.</summary>
    public required LabelDocument Document { get; init; }

    /// <summary>
    /// Für <c>DataContext.ReadFile</c>: liefert nur Dateien derselben Ablage, mit den Rechten des Handelnden, und wirft sonst. Liest bei Bedarf
    /// aus der Datenbank, daher nie in einer Schreibtransaktion rechnen. Immer setzen – ohne sie blieben Verweise aus Variablen leer.
    /// </summary>
    public required Func<string, byte[]> ReadFile { get; init; }

    /// <summary>
    /// Für <c>DatabaseJob.Load</c>: nur freigegebene Datenverbindungen, ohne eigene Ziele der Vorlage, mit Grenzen für Zeit und Datensätze.
    /// <c>null</c>, wenn die Vorlage keine Datenbank benutzt.
    /// </summary>
    public DatabaseContext? Databases
    {
        get => _databases ?? Connections?.Context;
        init => _databases = value;
    }

    /// <summary>Geöffnete Datenverbindungen hinter <see cref="Databases"/>.</summary>
    public IDataConnectionScope? Connections { get; init; }

    /// <summary>Befunde unterhalb von <see cref="TemplateIssueSeverity.Error"/>; bei <see cref="TemplateUse.Preview"/> auch fehlende Dateien und andere Fehler, damit sie sichtbar werden.</summary>
    public IReadOnlyList<TemplateIssue> Issues { get; init; } = [];

    /// <summary>Grenzen für diesen Vorgang.</summary>
    public required TemplateLimits Limits { get; init; }

    /// <summary>Zugriffe auf Dateien der Ablage, Datenbanken oder globale Variablen: Das Ergebnis hängt nicht nur von Vorlage und Werten ab.</summary>
    public bool ReadsOutside { get; init; }

    /// <summary>
    /// Meldung von Plakette ohne die inneren Pfade, unter denen die Vorlage Dateien der Ablage sieht. Vor jeder Ausgabe an Benutzer anwenden.
    /// </summary>
    public string CleanMessage(string message) => CleanUp?.Clean(message) ?? message;

    /// <summary>
    /// Datenquellen, die die Prüfung selbst in <see cref="Document"/> angelegt hat. Ihre Werte sind innere Pfade und Bilddaten und gehören nicht in
    /// Verlauf oder Antworten.
    /// </summary>
    public IReadOnlySet<string> HelperNames { get; init; } = new HashSet<string>();

    /// <summary>Was nach dem Vorgang wegmuss.</summary>
    internal TemplateSandbox? CleanUp { get; init; }

    /// <summary>Schließt die Datenverbindungen und löscht zwischengelegte Dateien.</summary>
    public void Dispose()
    {
        Connections?.Dispose();
        CleanUp?.Dispose();
    }
}

/// <summary>Grenzen gegen übergroße oder bösartige Vorlagen und Aufträge.</summary>
public sealed record TemplateLimits
{
    /// <summary>Etiketten je Auftrag (Menge × Kopien).</summary>
    public int MaxLabels { get; init; } = 100_000;

    /// <summary>
    /// Zeichen eines Zählers über Buchstaben. Jeder Schritt rechnet mit allen Stellen, und der neue Stand entsteht in der Transaktion, die alle
    /// anderen warten lässt: Tausende Stellen hielten den ganzen Server an.
    /// </summary>
    public const int MaxCounterLength = 100;

    /// <summary>Datensätze aus Datenverbindungen.</summary>
    public int MaxRecords { get; init; } = 100_000;

    /// <summary>Bildpunkte eines gerenderten Etiketts.</summary>
    public long MaxPixels { get; init; } = 200_000_000;

    /// <summary>Größe der Druckdaten in Byte.</summary>
    public long MaxOutputBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Rechenzeit für Daten und Druckdaten.</summary>
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Prüft Vorlagen als feindliche Eingaben (ARCHITEKTUR.md Abschnitt 5): beim Hochladen, vor jedem Druck und vor jeder Vorschau. Kein anderer
/// Weg führt von den Bytes einer Vorlage zu einem Dokument.
/// </summary>
public interface ITemplateGuard
{
    /// <summary>Prüft Inhalt vor dem Ablegen. Unlesbarer Inhalt ist ein Befund <see cref="TemplateIssueSeverity.Blocked"/>, keine Ausnahme.</summary>
    /// <param name="content">Hochgeladener Inhalt.</param>
    /// <param name="folderId">Zielordner; Verweise auf Dateien gelten ab dort.</param>
    /// <param name="ct">Abbruch.</param>
    Task<TemplateReport> InspectAsync(byte[] content, string? folderId, CancellationToken ct = default);

    /// <summary>
    /// Öffnet eine Vorlage für einen Vorgang und lädt vorab, was sie aus der Ablage braucht. Verweise auf Dateien gelten mit den Rechten des
    /// Handelnden. Wirft 422 mit Feldfehlern unter <c>template</c>, wenn etwas unzulässig ist oder fehlt; für <see cref="TemplateUse.Preview"/>
    /// nur bei Unzulässigem, damit sich auch eine unfertige Vorlage ansehen lässt.
    /// </summary>
    /// <remarks>
    /// Sind zu einer veröffentlichten Revision Dateien festgehalten (<see cref="Approval.IApprovalGate.ApprovedFilesAsync"/>), gelten deren Inhalte.
    /// Ob es die Dateien noch gibt und der Handelnde sie lesen darf, entscheidet weiter der Stand von jetzt.
    /// </remarks>
    Task<GuardedTemplate> OpenAsync(IAccess access, TemplateFile template, TemplateUse use, CancellationToken ct = default);

    /// <summary>
    /// Was die Vorlage jetzt beim Drucken von außerhalb holen würde, ohne Rücksicht auf Rechte – für die Freigabe, nie für die Ausgabe an
    /// Benutzer. Unlesbare Vorlagen holen nichts.
    /// </summary>
    Task<TemplateLinks> LinksAsync(byte[] content, string? folderId, CancellationToken ct = default) => Task.FromResult(TemplateLinks.None);
}

/// <summary>Was eine Vorschau zeigen soll.</summary>
public sealed record PreviewRequest
{
    /// <summary>Vorlage; aus <see cref="ILibrary.GetForPrintAsync"/> mit <see cref="TemplateUse.Preview"/> oder <see cref="TemplateUse.Print"/>.</summary>
    public required TemplateFile Template { get; init; }

    /// <summary>Eingaben; ohne gelten die Vorgaben der Vorlage.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();

    /// <summary>Welches Etikett der Vorlage (ab 0).</summary>
    public int LabelIndex { get; init; }

    /// <summary>Welches Exemplar der Menge (ab 0); Zähler laufen entsprechend, ohne etwas zu reservieren.</summary>
    public int Copy { get; init; }

    /// <summary>Menge des ganzen Auftrags, damit „1 von 10“ stimmt; ohne Angabe zählt die Menge bis zum gezeigten Exemplar.</summary>
    public int? Quantity { get; init; }

    /// <summary>Werte globaler Variablen vor dem ersten Exemplar, etwa für einen früheren Auftrag; was fehlt, gilt wie jetzt.</summary>
    public IReadOnlyDictionary<string, string>? Globals { get; init; }

    /// <summary>Gemerkte Werte der Vorlage vor dem ersten Exemplar (Zähler, die von Auftrag zu Auftrag weiterlaufen).</summary>
    public IReadOnlyDictionary<string, Plakette.Core.Data.RememberedValue>? Remembered { get; init; }

    /// <summary>
    /// Fertige Werte eines gedruckten Etiketts aus dem Verlauf. Sie gelten, wie sie sind, statt neu berechnet zu werden – sonst zeigten Zähler,
    /// Datum und Datenbankfelder den heutigen Stand. Fehlende Eingaben sind dann kein Fehler.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Printed { get; init; }

    /// <summary>Größte Kantenlänge in Bildpunkten; <c>null</c> = Auflösung des Druckers.</summary>
    public int? MaxSize { get; init; }

    /// <summary>Drucker, für den gezeigt wird (Auflösung, Name); freiwillig.</summary>
    public string? PrinterId { get; init; }
}

/// <summary>Fertige Vorschau.</summary>
/// <param name="Png">Bild.</param>
/// <param name="Width">Breite in Bildpunkten.</param>
/// <param name="Height">Höhe in Bildpunkten.</param>
/// <param name="Tag">Kennung des Inhalts für <c>ETag</c>.</param>
public sealed record PreviewImage(byte[] Png, int Width, int Height, string Tag);

/// <summary>Zeichnet Vorschaubilder mit begrenzter Gleichzeitigkeit und Zwischenspeicher. Nie in einer Schreibtransaktion aufrufen.</summary>
public interface IPreviewRenderer
{
    /// <summary>Vorschau eines Etiketts; 422 bei fehlerhaften Werten.</summary>
    Task<PreviewImage> RenderAsync(IAccess access, PreviewRequest request, CancellationToken ct = default);
}

/// <summary>
/// Eingriffe der Freigabe in die Ablage, in der Transaktion des Übergangs. Umgesetzt von <c>library</c> in einer eigenen Klasse, die
/// <see cref="Approval.IApprovalGate"/> nicht braucht – sonst entsteht ein Kreis in den Diensten.
/// </summary>
public interface IRevisionPublishing
{
    /// <summary>
    /// Macht eine Revision zur veröffentlichten: Hauptnummer steigt (<c>1.3</c> → <c>2.0</c>), die bisher veröffentlichte wird abgelöst.
    /// Liefert die neue Nummer.
    /// </summary>
    Task<string> PublishAsync(DbTx tx, Actor actor, string revisionId);

    /// <summary>Zieht die Veröffentlichung zurück; danach ist die Datei nicht mehr druckbar, bis wieder eine Revision veröffentlicht ist.</summary>
    Task WithdrawAsync(DbTx tx, Actor actor, string revisionId);
}

/// <summary>Schreibschutz einer Quelle, deren Dateien der Abgleich holt.</summary>
/// <param name="SourceId">Quelle.</param>
/// <param name="SourceName">Name der Quelle.</param>
public sealed record LibraryProtection(string SourceId, string SourceName);

/// <summary>
/// Ordner und Dateien, die ein Abgleich verwaltet, ändert hier niemand von Hand. Freigabe, Druck und Stilllegen bleiben möglich. Wer als
/// <see cref="ActorKind.System"/> handelt, ist nicht betroffen: So schreibt der Abgleich selbst.
/// </summary>
public interface ILibraryProtection
{
    /// <summary>Geschützte Ordner unter <paramref name="folderIds"/>.</summary>
    Task<IReadOnlyDictionary<string, LibraryProtection>> FoldersAsync(DbSession session, IReadOnlyCollection<string> folderIds);

    /// <summary>Schutz einer Datei, über ihren Ordner oder für sie allein.</summary>
    Task<LibraryProtection?> FileAsync(DbSession session, string fileId, string? folderId);

    /// <summary>Fehler, mit dem eine Änderung abgelehnt wird.</summary>
    ApiException Refusal(LibraryProtection protection, string name);
}

/// <summary>
/// Meldet Fassungen, die ein Modul noch braucht, z. B. ein Druckauftrag oder der Abgleich. Gefragt wird, bevor schnell aufeinanderfolgendes
/// Speichern eine Fassung ersetzt statt eine neue anzulegen, und bevor alte Entwürfe weggeräumt werden; was gebraucht wird, bleibt.
/// </summary>
public interface IRevisionUse
{
    /// <summary>Gebrauchte unter <paramref name="revisionIds"/>.</summary>
    Task<IReadOnlyCollection<string>> InUseAsync(DbSession session, IReadOnlyCollection<string> revisionIds);
}
