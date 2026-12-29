// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Automation;

/// <summary>Fehler der Automatik (6100–6199).</summary>
public static class AutomationErrors
{
    /// <summary>Entwurf hat noch Lücken; die Felder sagen welche.</summary>
    public static readonly ErrorCode Incomplete = new(422, "SET-6100", "automation.incomplete");

    /// <summary>Ordner, Port, Tabelle oder Postfach gehört schon einer laufenden Automatik.</summary>
    public static readonly ErrorCode SourceInUse = new(409, "SET-6101", "automation.sourceInUse");

    /// <summary>Automatik ist angehalten oder nie aktiviert.</summary>
    public static readonly ErrorCode NotRunning = new(409, "SET-6102", "automation.notRunning");

    /// <summary>Schlüssel des HTTP-Eingangs falsch.</summary>
    public static readonly ErrorCode KeyInvalid = new(401, "SET-6103", "automation.keyInvalid");

    /// <summary>Das Konto, mit dem die Automatik druckt, ist gesperrt oder gelöscht.</summary>
    public static readonly ErrorCode AccountUnavailable = new(409, "SET-6104", "automation.accountUnavailable");

    /// <summary>Eingabe passt nicht zum eingestellten Aufbau.</summary>
    public static readonly ErrorCode InputUnreadable = new(422, "SET-6105", "automation.inputUnreadable");

    /// <summary>Feld fehlt in der Eingabe.</summary>
    public static readonly ErrorCode FieldMissing = new(422, "SET-6106", "automation.fieldMissing");

    /// <summary>Kein Druck passt zu einem Datensatz.</summary>
    public static readonly ErrorCode NothingMatches = new(422, "SET-6107", "automation.nothingMatches");

    /// <summary>Menge oder Kopien sind keine brauchbare Zahl.</summary>
    public static readonly ErrorCode NumberInvalid = new(422, "SET-6108", "automation.numberInvalid");

    /// <summary>Formel gescheitert.</summary>
    public static readonly ErrorCode FormulaFailed = new(422, "SET-6109", "automation.formulaFailed");

    /// <summary>Zu viele Datensätze.</summary>
    public static readonly ErrorCode TooManyRecords = new(422, "SET-6110", "automation.tooManyRecords");

    /// <summary>Ordner nicht erreichbar oder nicht beschreibbar.</summary>
    public static readonly ErrorCode FolderUnavailable = new(422, "SET-6111", "automation.folderUnavailable");

    /// <summary>Ordner liegt nicht unter einem eingetragenen.</summary>
    public static readonly ErrorCode FolderNotAllowed = new(422, "SET-6112", "automation.folderNotAllowed");

    /// <summary>Port belegt oder nicht erlaubt.</summary>
    public static readonly ErrorCode PortUnavailable = new(422, "SET-6113", "automation.portUnavailable");

    /// <summary>Ob gedruckt wurde, lässt sich nicht mehr feststellen.</summary>
    public static readonly ErrorCode Unclear = new(409, "SET-6115", "automation.unclear");

    /// <summary>Eingabe ist nicht mehr gespeichert.</summary>
    public static readonly ErrorCode InputGone = new(409, "SET-6116", "automation.inputGone");

    /// <summary>In diesem Zustand nicht möglich.</summary>
    public static readonly ErrorCode WrongState = new(409, "SET-6117", "automation.wrongState");

    /// <summary>Mindestens ein Auftrag wurde nicht gedruckt.</summary>
    public static readonly ErrorCode NotPrinted = new(422, "SET-6118", "automation.notPrinted");

    /// <summary>Werte passen nicht zur Vorlage; nur in Meldungen, die Ausführung selbst nennt jedes Feld unter SET-1003.</summary>
    public static readonly ErrorCode ValuesInvalid = new(422, "SET-6138", "automation.valuesInvalidBecause");

    /// <summary>Lesen oder Rechnen dauerte zu lange.</summary>
    public static readonly ErrorCode TooSlow = new(422, "SET-6119", "automation.tooSlow");

    /// <summary>Vorlage ohne Angabe.</summary>
    public static readonly ErrorCode TemplateMissing = new(422, "SET-6120", "automation.templateMissing");

    /// <summary>Zu viele Eingaben warten schon.</summary>
    public static readonly ErrorCode QueueFull = new(503, "SET-6121", "automation.queueFull");

    /// <summary>Eingabe größer als erlaubt.</summary>
    public static readonly ErrorCode InputTooLarge = new(413, "SET-6122", "automation.inputTooLarge");

    /// <summary>Postfach nicht erreichbar.</summary>
    public static readonly ErrorCode MailboxFailed = new(422, "SET-6123", "automation.mailboxFailed");

    /// <summary>Unerwarteter Fehler beim Verarbeiten; Einzelheiten im Serverprotokoll.</summary>
    public static readonly ErrorCode Unexpected = new(500, "SET-6124", "automation.unexpected");

    /// <summary>Die Verbindung endete mitten in einer Nachricht.</summary>
    public static readonly ErrorCode InputIncomplete = new(422, "SET-6125", "automation.inputIncomplete");

    /// <summary>Neue Zeilen lassen sich nur an einer Zahl erkennen, die immer größer wird.</summary>
    public static readonly ErrorCode KeyNotNumber = new(422, "SET-6126", "automation.keyNotNumber");

    /// <summary>Eine Zeile lässt sich über ihren Schlüssel nicht wiederfinden; ohne das bliebe sie offen und würde immer wieder gedruckt.</summary>
    public static readonly ErrorCode RowNotFound = new(422, "SET-6127", "automation.rowNotFound");

    /// <summary>Mehrere Zeilen haben denselben Schlüssel.</summary>
    public static readonly ErrorCode KeyNotUnique = new(422, "SET-6128", "automation.keyNotUnique");

    /// <summary>Einzelne Dateien im Ordner lassen sich nicht holen; die übrigen laufen weiter.</summary>
    public static readonly ErrorCode FilesSkipped = new(422, "SET-6129", "automation.filesSkipped");

    /// <summary>Alle Verbindungen des TCP-Eingangs sind belegt.</summary>
    public static readonly ErrorCode ConnectionsFull = new(503, "SET-6130", "automation.connectionsFull");

    /// <summary>Beim Lesen dieser Eingabe ist der Server mehrmals ausgefallen.</summary>
    public static readonly ErrorCode InputCrashed = new(422, "SET-6131", "automation.inputCrashed");

    /// <summary>Der Mailserver ist nicht eingetragen.</summary>
    public static readonly ErrorCode MailServerNotAllowed = new(422, "SET-6132", "automation.mailServerNotAllowed");

    /// <summary>Bei einer Zahl ist offen, ob ein Zeichen Tausender oder Nachkommastellen trennt.</summary>
    public static readonly ErrorCode NumberAmbiguous = new(422, "SET-6133", "automation.numberAmbiguous");

    /// <summary>Zu viele Spalten oder Werte.</summary>
    public static readonly ErrorCode TooManyValues = new(422, "SET-6134", "automation.tooManyValues");

    /// <summary>Beim Löschen ließen sich wartende Dateien nicht zurücklegen.</summary>
    public static readonly ErrorCode FilesNotReturned = new(409, "SET-6135", "automation.filesNotReturned");

    /// <summary>Den Drucker gibt es nicht, oder das Konto darf dort nicht drucken.</summary>
    public static readonly ErrorCode PrinterUnknown = new(422, "SET-6136", "automation.printerUnknown");

    /// <summary>Die genannte Vorlage gibt es nicht, oder das Konto darf sie nicht drucken.</summary>
    public static readonly ErrorCode TemplateUnknown = new(422, "SET-6137", "automation.templateUnknown");
}
