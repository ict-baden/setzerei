// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>
/// Zustand eines Druckauftrags (ARCHITEKTUR.md Abschnitt 9). Einen Auftrag gibt es erst mit gespeicherten Druckdaten: Bricht der Server
/// beim Vorbereiten ab, bleibt nichts zurück, und derselbe <see cref="PrintRequest.IdempotencyKey"/> ist wieder frei.
/// </summary>
public enum PrintJobState
{
    /// <summary>Druckdaten gespeichert, wartet auf den Sender.</summary>
    Queued,

    /// <summary>
    /// Angehalten: von Hand, bis zu einem Zeitpunkt, wegen zurückgezogener Freigabe oder weil eine Sicherung zurückgespielt wurde.
    /// </summary>
    Held,

    /// <summary>Drucker nicht bereit, vor dem ersten Byte; wird wiederholt.</summary>
    Waiting,

    /// <summary>Wird gerade übertragen.</summary>
    Sending,

    /// <summary>Vollständig übertragen.</summary>
    Sent,

    /// <summary>Bestätigt: vom Drucker oder, nach <see cref="Unclear"/>, von einem Menschen (<see cref="PrintJobInfo.ConfirmedBy"/>).</summary>
    Printed,

    /// <summary>
    /// Abbruch nach dem ersten Byte: Es ist offen, was gedruckt wurde. Nie automatisch wiederholen. Bleibt so, bis jemand nachgesehen hat:
    /// <see cref="PrintJobAction.ConfirmPrinted"/> oder <see cref="PrintJobAction.ConfirmNotPrinted"/>.
    /// </summary>
    Unclear,

    /// <summary>Endgültig gescheitert, nichts gedruckt.</summary>
    Failed,

    /// <summary>Abgebrochen, nichts gedruckt.</summary>
    Canceled,
}

/// <summary>Woher ein Auftrag kommt.</summary>
public enum PrintSource
{
    /// <summary>Oberfläche.</summary>
    Web,

    /// <summary>Webanwendung (Bedieneroberfläche).</summary>
    WebApp,

    /// <summary>Druck-API.</summary>
    Api,

    /// <summary>Automatik.</summary>
    Automation,

    /// <summary>Plakette am Arbeitsplatz.</summary>
    Client,

    /// <summary>Nachdruck.</summary>
    Reprint,

    /// <summary>Testdruck der Druckerverwaltung.</summary>
    Test,
}

/// <summary>Auslöser eines Auftrags genauer: Webanwendung, Auslöser der Automatik.</summary>
/// <param name="Kind">Art, z. B. <c>webapp</c>, <c>trigger</c>.</param>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name zum Zeitpunkt des Auftrags.</param>
public sealed record PrintOriginRef(string Kind, string Id, string Name);

/// <summary>Ein Druckwunsch.</summary>
public sealed record PrintRequest
{
    /// <summary>Vorlage: Kennung oder Pfad.</summary>
    public required string Template { get; init; }

    /// <summary>Revision; ohne Angabe die veröffentlichte.</summary>
    public string? Revision { get; init; }

    /// <summary>
    /// Kennung der Fassung, die der Aufrufer gesehen hat: Würde eine andere gedruckt, ist das 409. Ohne Angabe wird nicht verglichen. Fehlt in
    /// der Prüfsumme zum <see cref="IdempotencyKey"/>, wenn nichts angegeben ist, damit ältere Schlüssel weiter passen.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string? ExpectedRevisionId { get; init; }

    /// <summary>Drucker: Kennung oder Name. Fehlt er, gilt der in der Vorlage hinterlegte; passt keiner, 422 am Feld <c>printer</c>.</summary>
    public string? Printer { get; init; }

    /// <summary>Zahl der verschiedenen Etiketten; ohne Bedeutung, wenn <see cref="Records"/> oder eine Datenverbindung die Menge bestimmt.</summary>
    public int Quantity { get; init; } = 1;

    /// <summary>Kopien je Etikett.</summary>
    public int Copies { get; init; } = 1;

    /// <summary>Werte der Eingabefelder. Unbekannte Namen sind ein Fehler.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();

    /// <summary>Startwerte abgefragter Zähler.</summary>
    public IReadOnlyDictionary<string, long> CounterStarts { get; init; } = new Dictionary<string, long>();

    /// <summary>Mehrere Datensätze: je Eintrag <see cref="Quantity"/> Etiketten mit diesen Werten, zusätzlich zu <see cref="Values"/>. Ein Auftrag.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>>? Records { get; init; }

    /// <summary>Herkunft.</summary>
    public required PrintSource Source { get; init; }

    /// <summary>Webanwendung oder Auslöser.</summary>
    public PrintOriginRef? Origin { get; init; }

    /// <summary>Bezeichnung für Warteschlange und Verlauf.</summary>
    public string? JobName { get; init; }

    /// <summary>
    /// Gleicher Schlüssel desselben Handelnden innerhalb von 24 Stunden liefert den vorhandenen Auftrag; ein anderer Inhalt mit gleichem
    /// Schlüssel ist 409.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>0 = normal, bis 9 = zuerst. Über 0 nur mit <see cref="Permissions.PrintPriority"/>.</summary>
    public int Priority { get; init; }

    /// <summary>Erst ab diesem Zeitpunkt senden.</summary>
    public DateTimeOffset? HoldUntil { get; init; }

    /// <summary>
    /// Handelt für diesen Benutzer (Webanwendung mit Bediener, API-Zugang mit Personenangabe): Name für Etikett und Verlauf. Rechte kommen
    /// immer vom <see cref="IAccess"/>.
    /// </summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Name des Arbeitsplatzes für Etikett und Verlauf.</summary>
    public string? Computer { get; init; }

    /// <summary>
    /// Freie Angaben für den Verlauf, z. B. eine Losnummer; stehen nicht auf dem Etikett. Höchstens <see cref="MaxMetadata"/>, Namen bis 100, Werte
    /// bis 1000 Zeichen.
    /// </summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Weder der Verlauf noch der Auftrag heben die Werte der Etiketten auf (z. B. personenbezogene Angaben). Drucker, Vorlage, Mengen und Zeiten
    /// bleiben nachvollziehbar; neu erzeugen lässt sich ein solcher Auftrag nicht, unverändert nachdrucken bis zum Ende der Aufbewahrung schon.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OmitValues { get; init; }

    /// <summary>So viele freie Angaben nimmt ein Auftrag an.</summary>
    public const int MaxMetadata = 50;
}

/// <summary>Fertige Druckdaten ohne Vorlage. Nur mit <see cref="Permissions.PrintRaw"/>.</summary>
public sealed record RawPrintRequest
{
    /// <summary>Drucker: Kennung oder Name.</summary>
    public required string Printer { get; init; }

    /// <summary>Druckdaten in der Sprache des Druckers.</summary>
    public required byte[] Data { get; init; }

    /// <summary>Zahl der Etiketten, falls bekannt.</summary>
    public int Labels { get; init; }

    /// <summary>Herkunft.</summary>
    public required PrintSource Source { get; init; }

    /// <summary>Genauerer Auslöser.</summary>
    public PrintOriginRef? Origin { get; init; }

    /// <summary>Bezeichnung.</summary>
    public string? JobName { get; init; }

    /// <summary>Wie bei <see cref="PrintRequest.IdempotencyKey"/>.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>Wie bei <see cref="PrintRequest.OnBehalfOf"/>.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Wie bei <see cref="PrintRequest.Computer"/>.</summary>
    public string? Computer { get; init; }

    /// <summary>Wie bei <see cref="PrintRequest.Metadata"/>.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>Druckauftrag, wie andere Module ihn sehen.</summary>
public sealed record PrintJobInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Zustand.</summary>
    public required PrintJobState State { get; init; }

    /// <summary>Bezeichnung.</summary>
    public string? Name { get; init; }

    /// <summary>Drucker, in dessen Warteschlange er liegt (nach Umleitung und Wahl im Verbund).</summary>
    public required NamedRef Printer { get; init; }

    /// <summary>Druckergruppe; entscheidet mit über die Sichtbarkeit.</summary>
    public string? PrinterGroupId { get; init; }

    /// <summary>Vorlage; <c>null</c> bei fertigen Druckdaten.</summary>
    public NamedRef? Template { get; init; }

    /// <summary>Revision der Vorlage.</summary>
    public string? Revision { get; init; }

    /// <summary>Etiketten insgesamt, Kopien eingerechnet.</summary>
    public required int Labels { get; init; }

    /// <summary>Kopien je Etikett.</summary>
    public int Copies { get; init; } = 1;

    /// <summary>Wer gedruckt hat; dessen Rechte galten. Ohne Kennung und Namen, wenn es nicht gezeigt wird (<see cref="PersonHidden"/>) oder nicht mehr bekannt ist.</summary>
    public required PrincipalRef CreatedBy { get; init; }

    /// <summary>Personen dieses Auftrags sind bekannt, aber der Aufrufer darf sie nicht sehen.</summary>
    public bool PersonHidden { get; init; }

    /// <summary>Für wen gedruckt wurde (<see cref="PrintRequest.OnBehalfOf"/>).</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Arbeitsplatz (<see cref="PrintRequest.Computer"/>).</summary>
    public string? Computer { get; init; }

    /// <summary>Angenommen.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Letzter Wechsel des Zustands.</summary>
    public required DateTimeOffset ChangedAt { get; init; }

    /// <summary>
    /// Fehler bei <see cref="PrintJobState.Waiting"/>, <see cref="PrintJobState.Unclear"/> und <see cref="PrintJobState.Failed"/>; bei
    /// <see cref="PrintJobState.Held"/> der Grund, wenn nicht ein Mensch angehalten hat.
    /// </summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Wer einen unklaren Auftrag als gedruckt oder nicht gedruckt eingetragen hat; <c>null</c>, wenn es der Drucker gemeldet hat.</summary>
    public PrincipalRef? ConfirmedBy { get; init; }

    /// <summary>Herkunft.</summary>
    public required PrintSource Source { get; init; }

    /// <summary>Webanwendung oder Auslöser.</summary>
    public PrintOriginRef? Origin { get; init; }

    /// <summary>Früherer Auftrag, von dem dies ein Nachdruck ist.</summary>
    public string? ReprintOf { get; init; }

    /// <summary>Der Auftrag bestand schon (gleicher <see cref="PrintRequest.IdempotencyKey"/>).</summary>
    public bool Repeated { get; init; }
}

/// <summary>Aktion auf einen Auftrag.</summary>
public enum PrintJobAction
{
    /// <summary>Anhalten, solange nicht gesendet wird.</summary>
    Hold,

    /// <summary>Angehaltenen freigeben.</summary>
    Release,

    /// <summary>Abbrechen, solange nicht gesendet wird.</summary>
    Cancel,

    /// <summary>Wartenden sofort erneut versuchen.</summary>
    Retry,

    /// <summary>Unklaren abschließen: Die Etiketten sind gedruckt. Ergibt <see cref="PrintJobState.Printed"/>.</summary>
    ConfirmPrinted,

    /// <summary>
    /// Unklaren abschließen: Es wurde nichts Brauchbares gedruckt. Ergibt <see cref="PrintJobState.Failed"/>; neu gedruckt wird nur mit einem
    /// eigenen Nachdruck.
    /// </summary>
    ConfirmNotPrinted,
}

/// <summary>
/// Annahme und Steuerung von Druckaufträgen. Umgesetzt von <c>printing</c>. Alles, was scheitern kann, scheitert vor der Annahme als 4xx;
/// danach gibt es einen Auftrag mit Zustand.
/// </summary>
public interface IPrintService
{
    /// <summary>
    /// Prüft Rechte, Freigabe, Vorlage, Werte und Drucker, reserviert Zähler, erzeugt die Druckdaten und reiht ein. Kehrt zurück, sobald der
    /// Auftrag gespeichert ist; auf das Senden wartet <see cref="WaitAsync"/>.
    /// </summary>
    Task<PrintJobInfo> SubmitAsync(IAccess access, PrintRequest request, CancellationToken ct = default);

    /// <summary>Reiht fertige Druckdaten ein.</summary>
    Task<PrintJobInfo> SubmitRawAsync(IAccess access, RawPrintRequest request, CancellationToken ct = default);

    /// <summary>
    /// Prüft und erzeugt wie <see cref="SubmitAsync"/>, ohne Zähler zu verbrauchen und ohne Auftrag (Vorschau der Druckdaten, <c>POST /zpl</c>).
    /// Ist weder in der Anfrage noch in der Vorlage ein Drucker genannt, gilt ein allgemeiner ZPL-Drucker mit der Auflösung der Vorlage.
    /// </summary>
    Task<PrintData> RenderAsync(IAccess access, PrintRequest request, CancellationToken ct = default);

    /// <summary>
    /// Druckt einen früheren Auftrag erneut. Grund und Recht je nach Einstellung. Für <see cref="ReprintRequest.IdempotencyKey"/> gilt
    /// dasselbe wie bei <see cref="SubmitAsync"/>.
    /// </summary>
    Task<PrintJobInfo> ReprintAsync(IAccess access, string jobId, ReprintRequest request, CancellationToken ct = default);

    /// <summary>
    /// Auftrag, wenn der Handelnde ihn sehen darf, sonst 404: eigener, Recht <see cref="PrinterRight.Jobs"/> oder
    /// <see cref="Permissions.HistoryViewAll"/> bei sichtbarem Drucker.
    /// </summary>
    Task<PrintJobInfo> GetAsync(IAccess access, string jobId, CancellationToken ct = default);

    /// <summary>
    /// Wartet, bis der Auftrag <see cref="PrintJobState.Sent"/>, <see cref="PrintJobState.Printed"/>, <see cref="PrintJobState.Unclear"/>,
    /// <see cref="PrintJobState.Failed"/> oder <see cref="PrintJobState.Canceled"/> erreicht oder <paramref name="timeout"/> um ist; liefert den Stand.
    /// </summary>
    Task<PrintJobInfo> WaitAsync(IAccess access, string jobId, TimeSpan timeout, CancellationToken ct = default);

    /// <summary>
    /// Steuert einen Auftrag; 409, wenn der Zustand es nicht mehr zulässt. Eigene Aufträge steuert, wer sie sieht; fremde nur mit
    /// <see cref="PrinterRight.Jobs"/>. Jede Aktion steht mit Person und <paramref name="comment"/> im Verlauf des Auftrags.
    /// </summary>
    Task<PrintJobInfo> ControlAsync(IAccess access, string jobId, PrintJobAction action, string? comment = null, CancellationToken ct = default);
}

/// <summary>Wunsch nach einem Nachdruck.</summary>
public sealed record ReprintRequest
{
    /// <summary>Automatik oder Web-Anwendung, über die nachgedruckt wird; <c>null</c> = keine.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PrintOriginRef? Origin { get; init; }

    /// <summary>Anderer Drucker; nur gleiche Sprache und Auflösung, wenn aus gespeicherten Druckdaten gedruckt wird.</summary>
    public string? Printer { get; init; }

    /// <summary>Grund.</summary>
    public string? Reason { get; init; }

    /// <summary>Wie bei <see cref="PrintRequest.IdempotencyKey"/>: Zweimal geklickt oder nach einem Netzfehler wiederholt ist ein Nachdruck, nicht zwei.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>Wie bei <see cref="PrintRequest.OnBehalfOf"/>.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Wie bei <see cref="PrintRequest.Computer"/>.</summary>
    public string? Computer { get; init; }

    /// <summary>Neu aus Vorlage und Werten erzeugen statt der gespeicherten Druckdaten; Zähler laufen dann weiter.</summary>
    public bool Regenerate { get; init; }

    /// <summary>
    /// Nur diese Etiketten (ab 1); <c>null</c> = alle. Nur mit <see cref="Regenerate"/> oder wenn die Sprache es zulässt. Gezählt werden die
    /// verschiedenen Etiketten, nicht ihre Kopien.
    /// </summary>
    public IReadOnlyList<int>? Labels { get; init; }

    /// <summary>Kopien je Etikett; <c>null</c> = wie im früheren Auftrag. Eine andere Zahl geht unter denselben Bedingungen wie <see cref="Labels"/>.</summary>
    public int? Copies { get; init; }
}

/// <summary>Erzeugte Druckdaten.</summary>
/// <param name="Bytes">Daten in der Sprache des Druckers.</param>
/// <param name="Language">Sprache, wie Plakette sie nennt (<c>zpl</c>, <c>epl2</c> …).</param>
/// <param name="Labels">Zahl der Etiketten.</param>
/// <param name="Warnings">Hinweise als Text aus Plakette.</param>
public sealed record PrintData(byte[] Bytes, string Language, int Labels, IReadOnlyList<string> Warnings);

/// <summary>Zustandswechsel eines Auftrags, oder ein anderer Drucker bei gleichem Zustand.</summary>
/// <param name="Job">Stand nach dem Wechsel.</param>
/// <param name="From">Zustand davor; <c>null</c> bei der Annahme, gleich dem jetzigen, wenn nur der Drucker gewechselt hat.</param>
/// <param name="Actor">Wer den Wechsel veranlasst hat; <c>null</c>, wenn der Server selbst.</param>
public sealed record PrintJobChange(PrintJobInfo Job, PrintJobState? From, PrincipalRef? Actor = null);

/// <summary>
/// Reagiert auf Zustandswechsel (Verlauf, Tageszahlen, Automatik) und auf das Verschieben zu einem anderen Drucker. Als Dienst anmelden; läuft in der Transaktion des Wechsels, also nur
/// Datenbank, schnell und ohne Ausnahmen für Fachliches.
/// </summary>
public interface IPrintJobObserver
{
    /// <summary>Verarbeitet einen Wechsel.</summary>
    Task ChangedAsync(DbTx tx, PrintJobChange change);
}
