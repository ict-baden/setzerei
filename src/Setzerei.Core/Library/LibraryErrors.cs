// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Library;

/// <summary>Fehler des Moduls <c>library</c> (2000–2499).</summary>
public static class LibraryErrors
{
    /// <summary>Jemand hat die Datei ausgecheckt.</summary>
    public static readonly ErrorCode CheckedOut = new(409, "SET-2001", "library.checkedOut");

    /// <summary>Die Datei ist nicht ausgecheckt, jedenfalls nicht vom Handelnden.</summary>
    public static readonly ErrorCode NotCheckedOut = new(409, "SET-2002", "library.notCheckedOut");

    /// <summary>Die Datei ist stillgelegt.</summary>
    public static readonly ErrorCode Retired = new(409, "SET-2003", "library.retired");

    /// <summary>Noch keine Revision ist veröffentlicht.</summary>
    public static readonly ErrorCode NotPublished = new(409, "SET-2004", "library.notPublished");

    /// <summary>Diese Revision gibt es nicht (mehr).</summary>
    public static readonly ErrorCode RevisionNotFound = new(404, "SET-2005", "library.revisionNotFound");

    /// <summary>Entwürfe darf der Handelnde nicht öffnen.</summary>
    public static readonly ErrorCode DraftsForbidden = new(403, "SET-2006", "library.draftsForbidden");

    /// <summary>Dateien im Ordner verhindern das Löschen oder Verschieben.</summary>
    public static readonly ErrorCode FolderBlocked = new(409, "SET-2007", "library.folderBlocked");

    /// <summary>Veröffentlichtes löschen braucht ein eigenes Recht.</summary>
    public static readonly ErrorCode DeletePublished = new(403, "SET-2008", "library.deletePublishedForbidden");

    /// <summary>Diese Dateiart wird nicht angenommen.</summary>
    public static readonly ErrorCode TypeNotAllowed = new(422, "SET-2010", "library.typeNotAllowed");

    /// <summary>Die Datei ist größer als erlaubt.</summary>
    public static readonly ErrorCode FileTooLarge = new(413, "SET-2011", "library.fileTooLarge");

    /// <summary>Die Vorlage ist unlesbar oder greift auf Unzulässiges zu und wird nicht abgelegt.</summary>
    public static readonly ErrorCode TemplateBlocked = new(422, "SET-2012", "library.templateBlocked");

    /// <summary>Die Vorlage lässt sich so nicht drucken oder anzeigen.</summary>
    public static readonly ErrorCode TemplateInvalid = new(422, "SET-2013", "library.templateInvalid");

    /// <summary>Die Datei ist keine Etikettenvorlage.</summary>
    public static readonly ErrorCode NotATemplate = new(409, "SET-2014", "library.notATemplate");

    /// <summary>Ein Ordner kann nicht in sich selbst.</summary>
    public static readonly ErrorCode TargetInside = new(409, "SET-2015", "library.targetInside");

    /// <summary>Quelle und Ziel sind gleich.</summary>
    public static readonly ErrorCode TargetSame = new(409, "SET-2016", "library.targetSame");

    /// <summary>Der ursprüngliche Ordner fehlt.</summary>
    public static readonly ErrorCode OriginMissing = new(409, "SET-2017", "library.originMissing");

    /// <summary>Zu dieser Dateiart gibt es keine Vorschau.</summary>
    public static readonly ErrorCode NoPreview = new(409, "SET-2018", "library.noPreview");

    /// <summary>Die Berechnung hat zu lange gedauert.</summary>
    public static readonly ErrorCode TimedOut = new(503, "SET-2019", "library.timedOut");

    /// <summary>Zu viel auf einmal, z. B. für ein ZIP.</summary>
    public static readonly ErrorCode TooMuch = new(413, "SET-2020", "library.tooMuch");

    /// <summary>Ordner sind zu tief geschachtelt.</summary>
    public static readonly ErrorCode TooDeep = new(409, "SET-2021", "library.tooDeep");

    /// <summary>Ein Ordner ist kopiert, einzelne Dateien darin nicht.</summary>
    public static readonly ErrorCode CopyIncomplete = new(409, "SET-2022", "library.copyIncomplete");

    /// <summary>Neue oder geänderte Druckerbefehle in einer Vorlage brauchen das Recht, Druckerbefehle zu senden.</summary>
    public static readonly ErrorCode PrinterCommands = new(403, "SET-2023", "library.printerCommandsForbidden");

    /// <summary>Die Änderungen seit diesem Stand gibt es nicht mehr; die Ablage neu lesen.</summary>
    public static readonly ErrorCode ChangesGone = new(410, "SET-2024", "library.changesGone");
}
