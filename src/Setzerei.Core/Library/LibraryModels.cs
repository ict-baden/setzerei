// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Ordner der Ablage.</summary>
public sealed record FolderItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Übergeordneter Ordner; <c>null</c> = Wurzel.</summary>
    public string? ParentId { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Vollständiger Pfad ohne führenden Schrägstrich.</summary>
    public required string Path { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Schlagwörter.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Geltender Freigabeablauf, auch geerbt.</summary>
    public string? WorkflowId { get; init; }

    /// <summary>Was der Handelnde hier darf.</summary>
    public required IReadOnlyList<FolderRight> Rights { get; init; }

    /// <summary>Nur zum Durchgehen sichtbar: Der Handelnde sieht einen Ordner darunter, diesen selbst nicht.</summary>
    public bool Passage { get; init; }

    /// <summary>Zahl der sichtbaren Dateien direkt darin.</summary>
    public int FileCount { get; init; }

    /// <summary>Angelegt.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }

    /// <summary>Name der Quelle, deren Abgleich diesen Ordner schreibgeschützt hält; Schreiben und Löschen fehlen dann in <see cref="Rights"/>.</summary>
    public string? ProtectedBy { get; init; }
}

/// <summary>Baum der sichtbaren Ordner und die Rechte an der Wurzel.</summary>
public sealed record FolderTree(IReadOnlyList<FolderRight> RootRights, int RootFileCount, IReadOnlyList<FolderItem> Items)
{
    /// <summary>Freigabeablauf für Dateien direkt in der Wurzel.</summary>
    public string? RootWorkflowId { get; init; }
}

/// <summary>Neuer oder geänderter Ordner.</summary>
public sealed record FolderInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Übergeordneter Ordner, nur beim Anlegen; zum Verschieben <c>/library/move</c>.</summary>
    public string? ParentId { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Alle Schlagwörter.</summary>
    public Optional<IReadOnlyList<string>> Tags { get; init; }
}

/// <summary>Sperre einer Datei durch Auschecken.</summary>
/// <param name="By">Wer.</param>
/// <param name="Since">Seit wann.</param>
/// <param name="Mine">Der Handelnde selbst.</param>
/// <param name="SavedAt">Wann zuletzt ein Zwischenstand gespeichert wurde; <c>null</c> = nichts gespeichert.</param>
public sealed record FileLock(PrincipalRef? By, DateTimeOffset Since, bool Mine, DateTimeOffset? SavedAt);

/// <summary>Datei in Listen. Wer keine Entwürfe sehen darf, bekommt die Angaben der veröffentlichten Revision.</summary>
public record FileItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Ordner; <c>null</c> = Wurzel.</summary>
    public string? FolderId { get; init; }

    /// <summary>Name mit Endung.</summary>
    public required string Name { get; init; }

    /// <summary>Vollständiger Pfad ohne führenden Schrägstrich.</summary>
    public required string Path { get; init; }

    /// <summary>Art.</summary>
    public required LibraryFileKind Kind { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Schlagwörter.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Kennung der Revision, auf die sich die Angaben beziehen.</summary>
    public required string RevisionId { get; init; }

    /// <summary>Nummer dieser Revision.</summary>
    public required string Revision { get; init; }

    /// <summary>Veröffentlichte Revision oder <c>null</c>.</summary>
    public string? PublishedRevision { get; init; }

    /// <summary>Größe in Byte.</summary>
    public required long Size { get; init; }

    /// <summary>Prüfsumme des Inhalts (SHA-256).</summary>
    public required string ContentSha256 { get; init; }

    /// <summary>Breite des Etiketts in Millimetern.</summary>
    public double? Width { get; init; }

    /// <summary>Höhe des Etiketts in Millimetern.</summary>
    public double? Height { get; init; }

    /// <summary>Stillgelegt.</summary>
    public bool Retired { get; init; }

    /// <summary>Ausgecheckt.</summary>
    public FileLock? CheckedOut { get; init; }

    /// <summary>Stand der Freigabe; <c>null</c> ohne Ablauf.</summary>
    public ApprovalState? State { get; init; }

    /// <summary>Schwerster Befund der Prüfung oder <c>null</c>.</summary>
    public TemplateIssueSeverity? Issue { get; init; }

    /// <summary>Angelegt.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Zuletzt geändert.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Zuletzt geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung für Änderungen.</summary>
    public required int Version { get; init; }

    /// <summary>Fundstellen im Inhalt, nur bei der Suche darin.</summary>
    public IReadOnlyList<ContentHit>? Hits { get; init; }
}

/// <summary>Fundstelle im Inhalt einer Vorlage.</summary>
/// <param name="Kind"><c>object</c>, <c>text</c>, <c>barcode</c>, <c>image</c>, <c>variable</c>, <c>size</c>.</param>
/// <param name="Name">Name des Objekts oder der Variable.</param>
/// <param name="Value">Gefundener Text.</param>
public sealed record ContentHit(string Kind, string? Name, string Value);

/// <summary>Datei mit allem, was der Detailbereich zeigt.</summary>
public sealed record FileDetail : FileItem
{
    /// <summary>Kommentar der Revision.</summary>
    public string? Comment { get; init; }

    /// <summary>Befunde der Prüfung beim Ablegen.</summary>
    public IReadOnlyList<TemplateIssue> Issues { get; init; } = [];

    /// <summary>Rechte des Handelnden am Ordner.</summary>
    public required IReadOnlyList<FolderRight> Rights { get; init; }

    /// <summary>Vorgänge und was ihnen im Weg steht; <c>null</c> = möglich.</summary>
    public required IReadOnlyDictionary<string, ErrorInfo?> Actions { get; init; }

    /// <summary>Zahl der sichtbaren Revisionen.</summary>
    public required int RevisionCount { get; init; }

    /// <summary>Name der Quelle, die diese Datei verwaltet; hier ist sie schreibgeschützt.</summary>
    public string? ProtectedBy { get; init; }

    /// <summary>Mindestens eine sichtbare Revision stammt von einem anderen Server oder aus einem Bestand.</summary>
    public bool Foreign { get; init; }
}

/// <summary>Woher eine Revision kommt.</summary>
public enum RevisionOrigin
{
    /// <summary>Hochgeladen.</summary>
    Uploaded,

    /// <summary>Eingecheckt.</summary>
    CheckedIn,

    /// <summary>Auf eine ältere Revision zurückgesetzt.</summary>
    RolledBack,

    /// <summary>Aus einer anderen Datei kopiert.</summary>
    Copied,

    /// <summary>Beim Abgleich von einem anderen Server geholt.</summary>
    Synced,

    /// <summary>Aus einem Archiv oder Bestand übernommen.</summary>
    Imported,

    /// <summary>Aus einem Programm über das Netzlaufwerk gespeichert; <c>source</c> nennt das Gerät.</summary>
    Saved,
}

/// <summary>Eine Revision einer Datei.</summary>
public sealed record RevisionItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Nummer, z. B. <c>1.3</c>.</summary>
    public required string Number { get; init; }

    /// <summary>Neueste Revision.</summary>
    public bool Latest { get; init; }

    /// <summary>Derzeit veröffentlicht.</summary>
    public bool Published { get; init; }

    /// <summary>Wann veröffentlicht, auch wenn inzwischen abgelöst.</summary>
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Von wem veröffentlicht.</summary>
    public PrincipalRef? PublishedBy { get; init; }

    /// <summary>Größe in Byte.</summary>
    public required long Size { get; init; }

    /// <summary>Prüfsumme des Inhalts (SHA-256).</summary>
    public required string ContentSha256 { get; init; }

    /// <summary>Kommentar.</summary>
    public string? Comment { get; init; }

    /// <summary>Herkunft.</summary>
    public required RevisionOrigin Origin { get; init; }

    /// <summary>Nummer oder Pfad, aus dem sie entstand, oder das Gerät, von dem sie kam.</summary>
    public string? Source { get; init; }

    /// <summary>So oft hat ein Programm diese Fassung hintereinander gespeichert; sonst 1.</summary>
    public int Saves { get; init; } = 1;

    /// <summary>Stand der Freigabe.</summary>
    public ApprovalState? State { get; init; }

    /// <summary>Schwerster Befund.</summary>
    public TemplateIssueSeverity? Issue { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }
}

/// <summary>Änderbare Eigenschaften einer Datei.</summary>
public sealed record FileInput
{
    /// <summary>Fassung (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name mit Endung.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Alle Schlagwörter.</summary>
    public Optional<IReadOnlyList<string>> Tags { get; init; }

    /// <summary>Stillgelegt; braucht das Recht zum Verwalten.</summary>
    public Optional<bool> Retired { get; init; }

    /// <summary>Grund für das Stilllegen oder Reaktivieren; steht im Verlauf.</summary>
    public string? Comment { get; init; }
}

/// <summary>Was beim Hochladen geschieht, wenn der Name vergeben ist.</summary>
public enum UploadConflict
{
    /// <summary>Ablehnen.</summary>
    Error,

    /// <summary>Neue Revision der vorhandenen Datei.</summary>
    Revision,

    /// <summary>Beide behalten: Der neue Name bekommt eine laufende Nummer.</summary>
    Rename,
}

/// <summary>Eine hochgeladene Datei.</summary>
public sealed record UploadInput
{
    /// <summary>Zielordner; <c>null</c> = Wurzel.</summary>
    public string? FolderId { get; init; }

    /// <summary>Unterordner darin, die bei Bedarf angelegt werden, z. B. <c>Versand/Export</c>.</summary>
    public string? Path { get; init; }

    /// <summary>Dateiname mit Endung.</summary>
    public required string Name { get; init; }

    /// <summary>Verhalten bei vergebenem Namen.</summary>
    public UploadConflict Conflict { get; init; }

    /// <summary>Kommentar zur Revision.</summary>
    public string? Comment { get; init; }

    /// <summary>Inhalt.</summary>
    public required byte[] Content { get; init; }

    /// <summary>Kommt von einem Programm, das keine Fassungen kennt.</summary>
    internal ProgramSave? From { get; init; }
}

/// <summary>Was aus dem Hochladen wurde: <c>created</c>, <c>revised</c> oder <c>unchanged</c> (gleicher Inhalt).</summary>
public sealed record UploadResult(string Result, FileDetail File);

/// <summary>Eintrag im Papierkorb.</summary>
public sealed record TrashItem
{
    /// <summary>Kennung des Eintrags.</summary>
    public required string Id { get; init; }

    /// <summary><c>file</c> oder <c>folder</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>Kennung der Datei oder des Ordners.</summary>
    public required string ItemId { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Pfad des Ordners, aus dem gelöscht wurde.</summary>
    public required string Path { get; init; }

    /// <summary>Kennung dieses Ordners, solange es ihn gibt.</summary>
    public string? FolderId { get; init; }

    /// <summary>Der ursprüngliche Ordner ist gelöscht; zum Wiederherstellen ein Ziel angeben.</summary>
    public bool OriginMissing { get; init; }

    /// <summary>Zahl der Dateien darin.</summary>
    public required int FileCount { get; init; }

    /// <summary>Gelöscht.</summary>
    public required DateTimeOffset DeletedAt { get; init; }

    /// <summary>Gelöscht von.</summary>
    public PrincipalRef? DeletedBy { get; init; }

    /// <summary>Wann der Papierkorb den Eintrag von selbst entfernt.</summary>
    public DateTimeOffset? PurgeAt { get; init; }
}

/// <summary>Quelle und Ziel beim Verschieben und Kopieren.</summary>
public sealed record TransferInput
{
    /// <summary>Dateien.</summary>
    public IReadOnlyList<string>? FileIds { get; init; }

    /// <summary>Ordner samt Inhalt.</summary>
    public IReadOnlyList<string>? FolderIds { get; init; }

    /// <summary>Zielordner; <c>null</c> = Wurzel.</summary>
    public string? TargetFolderId { get; init; }
}

/// <summary>Ergebnis des Verschiebens, Kopierens oder Wiederherstellens je Eintrag.</summary>
public sealed record TransferResult(IReadOnlyList<TransferItem> Results);

/// <summary>Ein Eintrag davon.</summary>
/// <param name="Id">Angefragte Kennung.</param>
/// <param name="Ok">Gelungen.</param>
/// <param name="NewId">Kennung am Ziel; beim Kopieren eine neue.</param>
/// <param name="Name">Name am Ziel; mit laufender Nummer, wenn er dort vergeben war.</param>
/// <param name="Error">Grund, wenn es nicht ging.</param>
public sealed record TransferItem(string Id, bool Ok, string? NewId = null, string? Name = null, ErrorInfo? Error = null)
{
    /// <summary>Führt eine Aktion je Kennung aus; ein Fehler betrifft nur seinen Eintrag.</summary>
    internal static async Task<IReadOnlyList<TransferItem>> RunAsync(IEnumerable<string>? ids, Func<string, Task<(string Id, string Name)>> action)
    {
        var results = new List<TransferItem>();
        foreach (var id in (ids ?? []).Distinct(StringComparer.Ordinal))
        {
            try
            {
                var (newId, name) = await action(id);
                results.Add(new TransferItem(id, true, newId, name));
            }
            catch (ApiException ex)
            {
                results.Add(new TransferItem(id, false, Error: ex.ToInfo()));
            }
        }
        return results;
    }
}

/// <summary>Vorhandenes Schlagwort und wie oft es vorkommt.</summary>
public sealed record TagUsage(string Name, int Count);

/// <summary>Belegter Speicher.</summary>
/// <param name="Files">Dateien in der Ablage.</param>
/// <param name="Revisions">Revisionen dieser Dateien.</param>
/// <param name="LatestBytes">Bytes der neuesten Revisionen.</param>
/// <param name="RevisionBytes">Bytes aller Revisionen, gleiche Inhalte einmal gezählt.</param>
/// <param name="TrashFiles">Dateien im Papierkorb.</param>
/// <param name="TrashBytes">Bytes im Papierkorb.</param>
/// <param name="StoredObjects">Inhalte im Inhaltsspeicher, alle Module.</param>
/// <param name="StoredBytes">Belegte Bytes dort, gepackt.</param>
public sealed record LibraryUsage(int Files, int Revisions, long LatestBytes, long RevisionBytes, int TrashFiles, long TrashBytes, long StoredObjects, long StoredBytes);

/// <summary>Was Programme über die Ablage wissen müssen.</summary>
/// <param name="Versioning">Jedes Speichern legt eine Revision an.</param>
/// <param name="Numbering">Zählweise.</param>
/// <param name="CommentRequired">Kommentar ist Pflicht.</param>
/// <param name="MaxFileBytes">Größte Datei.</param>
/// <param name="Extensions">Angenommene Endungen.</param>
/// <param name="TrashDays">Tage bis zum Leeren des Papierkorbs; 0 = nie.</param>
/// <param name="FontFolderId">Ordner mit den Schriften des Servers.</param>
public sealed record LibraryInfo(bool Versioning, RevisionNumbering Numbering, bool CommentRequired, long MaxFileBytes, IReadOnlyList<string> Extensions, int TrashDays, string? FontFolderId);
