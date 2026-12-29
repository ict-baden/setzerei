// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Größe und Lagernummer des bedruckten Materials.</summary>
/// <param name="WidthMm">Breite in Millimetern.</param>
/// <param name="HeightMm">Höhe in Millimetern; <c>null</c> bei Endlosmaterial oder wechselnder Länge.</param>
/// <param name="StockNumber">Lagernummer, falls gepflegt.</param>
public sealed record PrintMaterial(double WidthMm, double? HeightMm, string? StockNumber = null);

/// <summary>Art eines Etiketts innerhalb eines Auftrags.</summary>
public enum PrintedLabelKind
{
    /// <summary>Inhalt.</summary>
    Content,

    /// <summary>Kopfetikett.</summary>
    Header,

    /// <summary>Fußetikett.</summary>
    Footer,
}

/// <summary>Ein verschiedenes Etikett eines Auftrags, in der Reihenfolge des Drucks.</summary>
public sealed record PrintedLabel
{
    /// <summary>So oft gedruckt, Kopien eingerechnet.</summary>
    public int Quantity { get; init; } = 1;

    /// <summary>Art.</summary>
    public PrintedLabelKind Kind { get; init; }

    /// <summary>Datensatz, aus dem es stammt (ab 1).</summary>
    public int? Record { get; init; }

    /// <summary>Gedruckte Werte: Name und fertiger Text.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
}

/// <summary>Was über einen Druckauftrag aufgehoben wird, aber nicht in <see cref="PrintJobInfo"/> steht.</summary>
public sealed record PrintJobRecord
{
    /// <summary>Verschiedene Etiketten.</summary>
    public IReadOnlyList<PrintedLabel> Labels { get; init; } = [];

    /// <summary>Freie Angaben des Aufrufers, z. B. eine Losnummer; stehen nicht auf dem Etikett.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    /// <summary>Material.</summary>
    public PrintMaterial? Material { get; init; }

    /// <summary>Werte dieses Auftrags nicht aufheben, auch wenn der Server sonst Werte aufzeichnet.</summary>
    public bool OmitValues { get; init; }

    /// <summary>Felder, deren Werte die Vorlage als „nicht protokollieren“ kennzeichnet; gespeichert wird nur, dass es sie gab.</summary>
    public IReadOnlyCollection<string> HiddenFields { get; init; } = [];
}

/// <summary>
/// Nimmt Werte, Material und freie Angaben eines Auftrags entgegen. Umgesetzt von <c>history</c>; <c>printing</c> ruft es bei der Annahme auf,
/// in derselben Transaktion und nach den Beobachtern (<see cref="IPrintJobObserver"/>).
/// </summary>
public interface IPrintJobRecorder
{
    /// <summary>
    /// Hebt die Angaben auf, soweit die Einstellungen es zulassen; ein zweiter Aufruf ersetzt sie. Ohne Auftrag im Verlauf geschieht nichts.
    /// </summary>
    Task RecordAsync(DbTx tx, string jobId, PrintJobRecord record);

    /// <summary>
    /// Übernimmt Werte, Material und freie Angaben eines früheren Auftrags für einen Nachdruck aus gespeicherten Druckdaten. Was dort nicht
    /// aufgezeichnet oder schon gelöscht ist, fehlt auch hier.
    /// </summary>
    /// <param name="tx">Transaktion der Annahme.</param>
    /// <param name="fromJobId">Früherer Auftrag.</param>
    /// <param name="jobId">Neuer Auftrag, schon im Verlauf.</param>
    /// <param name="labels">Nachgedruckte Etiketten (ab 1, aufsteigend, ohne Kopien gezählt); <c>null</c> = alle.</param>
    /// <param name="copies">Kopien je Etikett im neuen Auftrag.</param>
    Task CopyAsync(DbTx tx, string fromJobId, string jobId, IReadOnlyList<int>? labels, int copies) => Task.CompletedTask;
}

/// <summary>Obergruppe eines Zustands.</summary>
public enum JobStateGroup
{
    /// <summary>Wartet: angenommen, angehalten, Drucker nicht bereit.</summary>
    Open,

    /// <summary>Wird übertragen.</summary>
    Running,

    /// <summary>Gesendet oder bestätigt gedruckt.</summary>
    Good,

    /// <summary>Gescheitert oder unklar.</summary>
    Bad,

    /// <summary>Abgebrochen; zählt weder als gedruckt noch als Fehler.</summary>
    Canceled,
}

/// <summary>Druckverlauf für andere Module, z. B. „zuletzt gedruckt“ in einer Webanwendung. Geprüft werden dieselben Rechte wie auf der Verlaufsseite.</summary>
public interface IPrintHistory
{
    /// <summary>Aufträge; Felder siehe <c>GET /api/v1/history/jobs</c>.</summary>
    Task<Page<HistoryJob>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default);

    /// <summary>Ein Auftrag mit Einzelheiten; 404, wenn er fehlt oder nicht sichtbar ist.</summary>
    Task<HistoryJobDetail> GetAsync(IAccess access, string jobId, CancellationToken ct = default);

    /// <summary>Etiketten ab <paramref name="first"/> (ab 1) mit Mengen und, wenn erlaubt und noch vorhanden, Werten.</summary>
    Task<HistoryLabels> LabelsAsync(IAccess access, string jobId, int first = 1, int count = 1, CancellationToken ct = default);
}

/// <summary>Fehler der Module <c>history</c> und <c>reports</c> (4000–4999).</summary>
public static class HistoryErrors
{
    /// <summary>Vorschau nicht möglich: Vorlage, Revision oder Werte gibt es nicht mehr.</summary>
    public static readonly ErrorCode NoPreview = new(409, "SET-4002", "history.noPreview");

    /// <summary>Der Ordner für Archivdateien lässt sich nicht benutzen.</summary>
    public static readonly ErrorCode ArchiveFolder = new(409, "SET-4020", "history.archive.folderUnusable");

    /// <summary>Die Archivdatei fehlt.</summary>
    public static readonly ErrorCode ArchiveMissing = new(409, "SET-4021", "history.archive.fileMissing");

    /// <summary>Die Archivdatei ist verändert oder beschädigt.</summary>
    public static readonly ErrorCode ArchiveDamaged = new(409, "SET-4022", "history.archive.fileDamaged");

    /// <summary>Es läuft schon eine Bereinigung oder ein Archivlauf.</summary>
    public static readonly ErrorCode ArchiveBusy = new(409, "SET-4023", "history.archive.busy");

    /// <summary>Auswertung nach Benutzern ist ausgeschaltet.</summary>
    public static readonly ErrorCode UserReportOff = new(409, "SET-4030", "reports.userReportOff");
}
