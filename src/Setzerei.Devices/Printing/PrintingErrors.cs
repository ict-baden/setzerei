// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Printing;

/// <summary>Fehler des Moduls <c>printing</c> (3500–3999). Ab 3550 stehen sie nur an gespeicherten Aufträgen, nicht an Antworten.</summary>
public static class PrintingErrors
{
    /// <summary>Der Drucker ist stillgelegt.</summary>
    public static readonly ErrorCode PrinterDisabled = new(409, "SET-3500", "printing.printerDisabled");

    /// <summary>Der Drucker ist für Automatik gesperrt.</summary>
    public static readonly ErrorCode AutomationBlocked = new(409, "SET-3501", "printing.automationBlocked");

    /// <summary>Der Verbund hat kein Mitglied, auf dem der Handelnde drucken darf.</summary>
    public static readonly ErrorCode GroupEmpty = new(409, "SET-3502", "printing.groupEmpty");

    /// <summary>Gleicher Wiederholschlüssel mit anderem Inhalt.</summary>
    public static readonly ErrorCode KeyReused = new(409, "SET-3503", "printing.keyReused");

    /// <summary>Der Zustand des Auftrags lässt die Aktion nicht zu.</summary>
    public static readonly ErrorCode WrongState = new(409, "SET-3504", "printing.wrongState");

    /// <summary>Druckdaten passen nicht zu diesem Drucker (Sprache oder Auflösung).</summary>
    public static readonly ErrorCode Incompatible = new(409, "SET-3505", "printing.incompatible");

    /// <summary>Gespeicherte Druckdaten sind nach Ablauf der Aufbewahrung gelöscht.</summary>
    public static readonly ErrorCode DataExpired = new(409, "SET-3506", "printing.dataExpired");

    /// <summary>Gespeicherte Werte sind nach Ablauf der Aufbewahrung gelöscht.</summary>
    public static readonly ErrorCode ValuesExpired = new(409, "SET-3507", "printing.valuesExpired");

    /// <summary>Aus diesen Druckdaten lassen sich keine einzelnen Etiketten herauslösen.</summary>
    public static readonly ErrorCode LabelsInseparable = new(409, "SET-3508", "printing.labelsInseparable");

    /// <summary>Der Auftrag bestand aus fertigen Druckdaten und lässt sich nicht neu erzeugen.</summary>
    public static readonly ErrorCode RawNotRegenerable = new(409, "SET-3509", "printing.rawNotRegenerable");

    /// <summary>Die Vorlage liegt im Papierkorb oder ist gelöscht.</summary>
    public static readonly ErrorCode TemplateGone = new(409, "SET-3510", "printing.templateGone");

    /// <summary>Auftragsdatei nicht lesbar.</summary>
    public static readonly ErrorCode CommandFile = new(400, "SET-3511", "printing.commandFile");

    /// <summary>Druck in eine Datei ist auf dem Server nicht erlaubt.</summary>
    public static readonly ErrorCode PrintToFile = new(422, "SET-3512", "printing.printToFile");

    /// <summary>Die Druckdaten überschreiten die erlaubte Größe.</summary>
    public static readonly ErrorCode TooLarge = new(422, "SET-3513", "printing.tooLarge");

    /// <summary>Das Erzeugen der Druckdaten hat zu lange gedauert.</summary>
    public static readonly ErrorCode TooSlow = new(422, "SET-3514", "printing.tooSlow");

    /// <summary>Die Vorlage druckt nicht in ZPL.</summary>
    public static readonly ErrorCode NotZpl = new(422, "SET-3515", "printing.notZpl");

    /// <summary>Warteschlangen lassen sich hier nicht anhalten (Druckerverwaltung fehlt).</summary>
    public static readonly ErrorCode ControlUnavailable = new(409, "SET-3516", "printing.controlUnavailable");

    /// <summary>Die Auftragsdatei passt nicht zum Aufruf (z. B. genau ein Auftrag verlangt).</summary>
    public static readonly ErrorCode JobCount = new(422, "SET-3517", "printing.jobCount");

    /// <summary>Gedruckt würde eine andere Fassung als die, die der Aufrufer gesehen hat.</summary>
    public static readonly ErrorCode RevisionChanged = new(409, "SET-3518", "printing.revisionChanged");

    /// <summary>Verbindung abgelehnt.</summary>
    public static readonly ErrorCode Refused = new(503, "SET-3550", "printing.refused");

    /// <summary>Drucker antwortet nicht.</summary>
    public static readonly ErrorCode NoAnswer = new(503, "SET-3551", "printing.noAnswer");

    /// <summary>Rechnername nicht auflösbar.</summary>
    public static readonly ErrorCode HostNotFound = new(503, "SET-3552", "printing.hostNotFound");

    /// <summary>Verbindung aus einem anderen Grund gescheitert.</summary>
    public static readonly ErrorCode ConnectionFailed = new(503, "SET-3553", "printing.connectionFailed");

    /// <summary>Das Zertifikat des Druckers ist nicht das hinterlegte.</summary>
    public static readonly ErrorCode CertificateMismatch = new(503, "SET-3554", "printing.certificateMismatch");

    /// <summary>Adresse des Druckers ungültig.</summary>
    public static readonly ErrorCode AddressInvalid = new(503, "SET-3555", "printing.addressInvalid");

    /// <summary>Der Druckdienst am Ziel (LPD) hat den Auftrag abgewiesen.</summary>
    public static readonly ErrorCode QueueRefused = new(503, "SET-3556", "printing.queueRefused");

    /// <summary>Die Warteschlange des Betriebssystems hat den Auftrag nicht angenommen.</summary>
    public static readonly ErrorCode SystemQueue = new(503, "SET-3557", "printing.systemQueue");

    /// <summary>Dieser Weg zum Drucker wird hier nicht unterstützt.</summary>
    public static readonly ErrorCode ConnectionUnsupported = new(503, "SET-3558", "printing.connectionUnsupported");

    /// <summary>Der Drucker meldet einen Fehler (Material, Kopf, Pause).</summary>
    public static readonly ErrorCode NotReady = new(503, "SET-3559", "printing.notReady");

    /// <summary>Die Übertragung brach mittendrin ab.</summary>
    public static readonly ErrorCode Interrupted = new(503, "SET-3560", "printing.interrupted");

    /// <summary>Alles übertragen, aber der Drucker hat die Verbindung zurückgesetzt.</summary>
    public static readonly ErrorCode ResetAfterSend = new(503, "SET-3561", "printing.resetAfterSend");

    /// <summary>Der Server fiel während der Übertragung aus.</summary>
    public static readonly ErrorCode SenderLost = new(503, "SET-3562", "printing.senderLost");

    /// <summary>Angehalten, weil eine Sicherung zurückgespielt wurde.</summary>
    public static readonly ErrorCode Restored = new(503, "SET-3563", "printing.restored");

    /// <summary>Der Drucker wurde gelöscht.</summary>
    public static readonly ErrorCode PrinterGone = new(503, "SET-3564", "printing.printerGone");

    /// <summary>Die Umleitung führt auf einen Drucker, zu dem die Druckdaten nicht passen.</summary>
    public static readonly ErrorCode RedirectIncompatible = new(503, "SET-3565", "printing.redirectIncompatible");

    /// <summary>Von einem Menschen als nicht gedruckt eingetragen.</summary>
    public static readonly ErrorCode ConfirmedNotPrinted = new(503, "SET-3566", "printing.confirmedNotPrinted");

    /// <summary>Druckdaten fehlen im Speicher.</summary>
    public static readonly ErrorCode DataMissing = new(503, "SET-3567", "printing.dataMissing");

    /// <summary>Unerwarteter Fehler beim Senden, Einzelheiten im Protokoll.</summary>
    public static readonly ErrorCode SendFailed = new(503, "SET-3568", "printing.sendFailed");

    /// <summary>Der Puffer des Druckers musste geleert werden, bevor dieser Auftrag als gedruckt bestätigt war.</summary>
    public static readonly ErrorCode BufferCleared = new(503, "SET-3569", "printing.bufferCleared");

    /// <summary>Die Warteschlange des Druckers ist angehalten; ein Auftrag für einen Verbund wechselt deshalb das Gerät.</summary>
    public static readonly ErrorCode QueueHeld = new(503, "SET-3570", "printing.queueHeld");

    /// <summary>Der Computer mit dem Agenten ist nicht verbunden; nichts übertragen.</summary>
    public static readonly ErrorCode ComputerOffline = new(503, "SET-3590", "printing.computerOffline");

    /// <summary>Der Agent hat den Auftrag nicht übernommen; nichts übertragen.</summary>
    public static readonly ErrorCode ComputerNoAnswer = new(503, "SET-3591", "printing.computerNoAnswer");

    /// <summary>Verbindung zum Computer weg, nachdem der Agent das Senden begonnen haben kann.</summary>
    public static readonly ErrorCode ComputerLost = new(503, "SET-3592", "printing.computerLost");

    /// <summary>Der Verwalter des Computers hat dieses Ziel dort nicht erlaubt.</summary>
    public static readonly ErrorCode TargetNotAllowed = new(503, "SET-3593", "printing.targetNotAllowed");

    /// <summary>Der Agent kennt diese Art von Auftrag oder Drucker noch nicht.</summary>
    public static readonly ErrorCode AgentTooOld = new(503, "SET-3594", "printing.agentTooOld");

    /// <summary>Der Agent konnte die Druckdaten nicht oder nicht unversehrt abholen.</summary>
    public static readonly ErrorCode DataTransfer = new(503, "SET-3595", "printing.dataTransfer");

    /// <summary>Die Druckdaten kommen nicht bis zum Computer, die Leitung dorthin ist zu langsam oder reißt ab; nichts gedruckt.</summary>
    public static readonly ErrorCode DataStalled = new(503, "SET-3596", "printing.dataStalled");

    /// <summary>Alle Fehler des Moduls; der Server nimmt von einem Agenten nur diese an.</summary>
    internal static IReadOnlyDictionary<string, ErrorCode> All { get; } = typeof(PrintingErrors).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(f => f.FieldType == typeof(ErrorCode)).Select(f => (ErrorCode)f.GetValue(null)!).ToDictionary(e => e.Code, StringComparer.Ordinal);

    /// <summary>Fehler ohne Ausnahme, wie er an einem Auftrag steht.</summary>
    internal static ErrorInfo Info(this ErrorCode code, params (string Name, object? Value)[] args) => code.With(args).ToInfo();
}
