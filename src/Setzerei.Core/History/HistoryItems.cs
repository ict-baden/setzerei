// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;

namespace Setzerei.Core.History;

/// <summary>Druckauftrag in der Liste.</summary>
public sealed record HistoryJob
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Zustand.</summary>
    public required PrintJobState State { get; init; }

    /// <summary>Obergruppe des Zustands.</summary>
    public required JobStateGroup Group { get; init; }

    /// <summary>Bezeichnung.</summary>
    public string? Name { get; init; }

    /// <summary>Drucker.</summary>
    public required NamedRef Printer { get; init; }

    /// <summary>Druckergruppe.</summary>
    public string? PrinterGroupId { get; init; }

    /// <summary>Vorlage.</summary>
    public NamedRef? Template { get; init; }

    /// <summary>Revision der Vorlage.</summary>
    public string? Revision { get; init; }

    /// <summary>Etiketten, Kopien eingerechnet.</summary>
    public required int Labels { get; init; }

    /// <summary>Kopien je Etikett.</summary>
    public required int Copies { get; init; }

    /// <summary>Wer gedruckt hat; <c>null</c>, wenn es nicht bekannt ist oder nicht gezeigt wird (<see cref="PersonHidden"/>).</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Für wen gedruckt wurde.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Es ist bekannt, wer gedruckt hat, aber der Aufrufer darf es nicht sehen.</summary>
    public bool PersonHidden { get; init; }

    /// <summary>Rechner.</summary>
    public string? Computer { get; init; }

    /// <summary>Herkunft.</summary>
    public required PrintSource Source { get; init; }

    /// <summary>Webanwendung oder Auslöser.</summary>
    public PrintOriginRef? Origin { get; init; }

    /// <summary>Angenommen.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Letzter Wechsel des Zustands.</summary>
    public required DateTimeOffset ChangedAt { get; init; }

    /// <summary>Vollständig übertragen.</summary>
    public DateTimeOffset? SentAt { get; init; }

    /// <summary>Abgeschlossen, gleich mit welchem Ergebnis.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Fehler.</summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Zahl der Fehler, die zu diesem Auftrag gemeldet wurden.</summary>
    public required int Errors { get; init; }

    /// <summary>Früherer Auftrag, von dem dies ein Nachdruck ist.</summary>
    public string? ReprintOf { get; init; }

    /// <summary>Freie Angaben des Aufrufers.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    /// <summary>Material.</summary>
    public HistoryMaterial? Material { get; init; }

    /// <summary>Ergebnis der Sichtprüfung; <c>null</c>, solange keine gemeldet ist.</summary>
    public HistoryInspection? Inspection { get; init; }

    /// <summary>Aus einer Archivdatei zurückgeholt.</summary>
    public string? ArchiveId { get; init; }

    /// <summary>Gemeldet von einem Programm, nicht über diesen Server gedruckt.</summary>
    public required bool Reported { get; init; }
}

/// <summary>Material mit seiner Kennung für Filter und Auswertung.</summary>
/// <param name="Key">Kennung, z. B. <c>100x150</c> oder <c>58x?|A-17</c>.</param>
/// <param name="WidthMm">Breite in Millimetern.</param>
/// <param name="HeightMm">Höhe in Millimetern; <c>null</c> bei wechselnder Länge.</param>
/// <param name="StockNumber">Lagernummer.</param>
public sealed record HistoryMaterial(string Key, double WidthMm, double? HeightMm, string? StockNumber);

/// <summary>Zahl der geprüften Etiketten nach Ergebnis.</summary>
public sealed record HistoryInspection(int Passed, int Failed);

/// <summary>Druckauftrag mit Einzelheiten.</summary>
public sealed record HistoryJobDetail
{
    /// <summary>Angaben der Liste.</summary>
    public required HistoryJob Job { get; init; }

    /// <summary>Zustände in ihrer Reihenfolge.</summary>
    public required IReadOnlyList<HistoryStep> Steps { get; init; }

    /// <summary>Wer einen unklaren Auftrag abgeschlossen hat.</summary>
    public PrincipalRef? ConfirmedBy { get; init; }

    /// <summary>Beim Server eingegangen; später als <see cref="HistoryJob.CreatedAt"/>, wenn ein Programm nachgemeldet hat.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Zahl der verschiedenen Etiketten.</summary>
    public required int LabelRows { get; init; }

    /// <summary>Ob und warum Werte (nicht) da sind.</summary>
    public required HistoryValuesState Values { get; init; }

    /// <summary>Nachdrucke dieses Auftrags, soweit sichtbar.</summary>
    public required IReadOnlyList<HistoryJobLink> Reprints { get; init; }

    /// <summary>Früherer Auftrag, soweit er noch im Verlauf steht und sichtbar ist.</summary>
    public HistoryJobLink? Original { get; init; }

    /// <summary>Ereignisse und Fehler zu diesem Auftrag.</summary>
    public required IReadOnlyList<HistoryEvent> Events { get; init; }

    /// <summary>Eine Vorschau der Etiketten ist möglich.</summary>
    public required bool CanPreview { get; init; }
}

/// <summary>Verweis auf einen anderen Auftrag.</summary>
public sealed record HistoryJobLink(string Id, PrintJobState State, DateTimeOffset CreatedAt, int Labels);

/// <summary>Zustandswechsel.</summary>
public sealed record HistoryStep(DateTimeOffset At, PrintJobState State, ErrorInfo? Error);

/// <summary>Verbleib der gedruckten Werte.</summary>
public enum HistoryValuesState
{
    /// <summary>Es gab keine oder sie wurden nicht gemeldet.</summary>
    None,

    /// <summary>Vorhanden.</summary>
    Stored,

    /// <summary>Beim Druck nicht aufgezeichnet (Einstellung).</summary>
    NotRecorded,

    /// <summary>Nach Ablauf der Aufbewahrung gelöscht.</summary>
    Removed,

    /// <summary>Vorhanden, aber dem Aufrufer fehlt das Recht.</summary>
    Hidden,
}

/// <summary>Teil der Etiketten eines Auftrags.</summary>
/// <param name="Items">Etiketten.</param>
/// <param name="Total">Zahl aller verschiedenen Etiketten.</param>
/// <param name="Values">Verbleib der Werte.</param>
public sealed record HistoryLabels(IReadOnlyList<HistoryLabel> Items, int Total, HistoryValuesState Values);

/// <summary>Ein verschiedenes Etikett eines Auftrags.</summary>
public sealed record HistoryLabel
{
    /// <summary>Laufende Nummer ab 1.</summary>
    public required int Number { get; init; }

    /// <summary>So oft gedruckt.</summary>
    public required int Quantity { get; init; }

    /// <summary>Art.</summary>
    public required PrintedLabelKind Kind { get; init; }

    /// <summary>Datensatz.</summary>
    public int? Record { get; init; }

    /// <summary>Werte; ein nicht aufgezeichneter Wert ist <c>null</c>.</summary>
    public IReadOnlyDictionary<string, string?>? Values { get; init; }

    /// <summary>Ergebnis der Sichtprüfung.</summary>
    public LabelInspection? Inspection { get; init; }
}

/// <summary>Sichtprüfung eines Etiketts.</summary>
public sealed record LabelInspection(bool Passed, string? Grade, string? Note, DateTimeOffset At);

/// <summary>Bearbeitungsstand eines Ereignisses.</summary>
public enum EventStatus
{
    /// <summary>Zur Kenntnis; nichts zu tun.</summary>
    Closed,

    /// <summary>Warnung oder Fehler, um die sich noch niemand gekümmert hat.</summary>
    Open,

    /// <summary>Erledigt: von Hand oder weil der Zustand vorbei ist.</summary>
    Resolved,
}

/// <summary>Ereignis oder Fehler.</summary>
public sealed record HistoryEvent
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Beim Server eingegangen.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Modul oder Programm.</summary>
    public required string Source { get; init; }

    /// <summary>Art; Text: <c>event.&lt;Art&gt;</c>.</summary>
    public required string Type { get; init; }

    /// <summary>Schweregrad.</summary>
    public required EventSeverity Severity { get; init; }

    /// <summary>Werte für den Text der Art.</summary>
    public required IReadOnlyDictionary<string, object?> Args { get; init; }

    /// <summary>Freier Text statt einer Art.</summary>
    public string? Message { get; init; }

    /// <summary>Technische Einzelheiten oder langer Text.</summary>
    public string? Detail { get; init; }

    /// <summary>Fehler.</summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Auslösende Person.</summary>
    public PrincipalRef? Actor { get; init; }

    /// <summary>Es ist bekannt, wer es war, aber der Aufrufer darf es nicht sehen.</summary>
    public bool PersonHidden { get; init; }

    /// <summary>Drucker.</summary>
    public NamedRef? Printer { get; init; }

    /// <summary>Druckergruppe.</summary>
    public string? PrinterGroupId { get; init; }

    /// <summary>Vorlage.</summary>
    public NamedRef? File { get; init; }

    /// <summary>Druckauftrag.</summary>
    public string? JobId { get; init; }

    /// <summary>Ereignis, aus dem dieses folgt.</summary>
    public string? ParentId { get; init; }

    /// <summary>Auslöser oder Webanwendung.</summary>
    public NamedRef? Origin { get; init; }

    /// <summary>Rechner.</summary>
    public string? Computer { get; init; }

    /// <summary>Bearbeitungsstand.</summary>
    public required EventStatus Status { get; init; }

    /// <summary>Erledigt am.</summary>
    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>Erledigt von; <c>null</c>, wenn der Zustand von selbst endete.</summary>
    public PrincipalRef? ResolvedBy { get; init; }

    /// <summary>Anmerkung beim Erledigen.</summary>
    public string? ResolvedComment { get; init; }

    /// <summary>Aus einer Archivdatei zurückgeholt.</summary>
    public string? ArchiveId { get; init; }
}

/// <summary>Zeile von <c>history_jobs</c>.</summary>
internal sealed class JobRow
{
    public string Id { get; set; } = "";
    public string State { get; set; } = "";
    public string StateGroup { get; set; } = "";
    public string? Name { get; set; }
    public string PrinterId { get; set; } = "";
    public string PrinterName { get; set; } = "";
    public string? PrinterGroupId { get; set; }
    public string? TemplateId { get; set; }
    public string? TemplateName { get; set; }
    public string? Revision { get; set; }
    public int Labels { get; set; }
    public int Copies { get; set; }
    public string? PersonKind { get; set; }
    public string? PersonId { get; set; }
    public string? PersonName { get; set; }
    public string? OnBehalfOf { get; set; }
    public string? ConfirmedBy { get; set; }
    public string? Computer { get; set; }
    public string Source { get; set; } = "";
    public string? OriginKind { get; set; }
    public string? OriginId { get; set; }
    public string? OriginName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? ErrorKey { get; set; }
    public string? Error { get; set; }
    public string? ReprintOf { get; set; }
    public string? Metadata { get; set; }
    public string? MaterialKey { get; set; }
    public long? MaterialWidth { get; set; }
    public long? MaterialHeight { get; set; }
    public string? MaterialStock { get; set; }
    public int LabelRows { get; set; }
    public string ValuesState { get; set; } = "none";
    public int Errors { get; set; }
    public int InspectedPassed { get; set; }
    public int InspectedFailed { get; set; }
    public int? CountedDay { get; set; }
    public string? ExternalKey { get; set; }
    public bool Incomplete { get; set; }
    public string? ArchiveId { get; set; }

    public JobRow Copy() => (JobRow)MemberwiseClone();

    /// <summary>Für die API; Personen nur, wenn <paramref name="view"/> sie zeigt.</summary>
    public HistoryJob ToItem(PersonView view)
    {
        var person = PersonKind is null ? null : new PrincipalRef(PersonId, PersonName ?? "", EnumText.Parse<ActorKind>(PersonKind));
        var visible = view.Shows(person);
        var customer = view.All || (PersonId is not null && PersonId == view.OwnId); // auch hinter einem Programm steht ein Mensch
        return new HistoryJob
        {
            Id = Id, State = EnumText.Parse<PrintJobState>(State), Group = EnumText.Parse<JobStateGroup>(StateGroup), Name = Name,
            Printer = new NamedRef(PrinterId, PrinterName), PrinterGroupId = PrinterGroupId, Template = TemplateId is null && TemplateName is null ? null : new NamedRef(TemplateId ?? "", TemplateName ?? ""),
            Revision = Revision, Labels = Labels, Copies = Copies, CreatedBy = visible ? person : null, OnBehalfOf = customer ? OnBehalfOf : null, PersonHidden = (person is not null && !visible) || (OnBehalfOf is not null && !customer),
            Computer = Computer, Source = EnumText.Parse<PrintSource>(Source), Origin = OriginKind is null ? null : new PrintOriginRef(OriginKind, OriginId ?? "", OriginName ?? ""),
            CreatedAt = CreatedAt, ChangedAt = ChangedAt, SentAt = SentAt, FinishedAt = FinishedAt, Error = SetzereiJson.Read<ErrorInfo>(Error), Errors = Errors, ReprintOf = ReprintOf,
            Metadata = SetzereiJson.Read<Dictionary<string, string>>(Metadata) ?? [], Material = Materials.Of(MaterialKey, MaterialWidth, MaterialHeight, MaterialStock),
            Inspection = InspectedPassed + InspectedFailed > 0 ? new HistoryInspection(InspectedPassed, InspectedFailed) : null, ArchiveId = ArchiveId, Reported = ExternalKey is not null,
        };
    }
}

/// <summary>Zeile von <c>history_events</c>.</summary>
internal sealed class EventRow
{
    public string Id { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string Source { get; set; } = "";
    public string Type { get; set; } = "";
    public string Severity { get; set; } = "";
    public string? ErrorKey { get; set; }
    public string? Error { get; set; }
    public string Args { get; set; } = "{}";
    public string? Message { get; set; }
    public string? Detail { get; set; }
    public string? PersonKind { get; set; }
    public string? PersonId { get; set; }
    public string? PersonName { get; set; }
    public string? PrinterId { get; set; }
    public string? PrinterName { get; set; }
    public string? PrinterGroupId { get; set; }
    public string? FileId { get; set; }
    public string? FileName { get; set; }
    public string? JobId { get; set; }
    public string? ParentId { get; set; }
    public string? OriginId { get; set; }
    public string? OriginName { get; set; }
    public string? Computer { get; set; }
    public string? ConditionKey { get; set; }
    public string Status { get; set; } = "";
    public DateTimeOffset? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public string? ResolvedComment { get; set; }
    public string? ExternalKey { get; set; }
    public string? ArchiveId { get; set; }

    public HistoryEvent ToItem(PersonView view)
    {
        var person = PersonKind is null ? null : new PrincipalRef(PersonId, PersonName ?? "", EnumText.Parse<ActorKind>(PersonKind));
        var visible = view.Shows(person);
        var resolver = PrincipalRef.FromColumn(ResolvedBy);
        return new HistoryEvent
        {
            Id = Id, At = At, ReceivedAt = ReceivedAt, Source = Source, Type = Type, Severity = EnumText.Parse<EventSeverity>(Severity), Args = SetzereiJson.Read<Dictionary<string, object?>>(Args) ?? [],
            Message = Message, Detail = Detail, Error = SetzereiJson.Read<ErrorInfo>(Error), Actor = visible ? person : null, PersonHidden = person is not null && !visible,
            Printer = PrinterId is null && PrinterName is null ? null : new NamedRef(PrinterId ?? "", PrinterName ?? ""), PrinterGroupId = PrinterGroupId, File = FileId is null && FileName is null ? null : new NamedRef(FileId ?? "", FileName ?? ""),
            JobId = JobId, ParentId = ParentId, Origin = OriginId is null && OriginName is null ? null : new NamedRef(OriginId ?? "", OriginName ?? ""), Computer = Computer,
            Status = EnumText.Parse<EventStatus>(Status), ResolvedAt = ResolvedAt, ResolvedBy = view.Shows(resolver) ? resolver : null, ResolvedComment = ResolvedComment, ArchiveId = ArchiveId,
        };
    }
}

/// <summary>Kennung eines Materials aus Breite, Höhe und Lagernummer, auf Zehntelmillimeter gerundet.</summary>
internal static class Materials
{
    /// <summary>Maß in Mikrometern, einheitlich auf 0,1 mm gerundet: 50,8 mm und 2 Zoll sind dasselbe Material.</summary>
    public static long Micrometers(double millimeters) => (long)Math.Round(millimeters * 10, MidpointRounding.AwayFromZero) * 100;

    public static string KeyOf(PrintMaterial material) =>
        $"{Text(Micrometers(material.WidthMm))}x{(material.HeightMm is { } height ? Text(Micrometers(height)) : "?")}{(material.StockNumber is { Length: > 0 } stock ? "|" + stock : "")}";

    /// <summary>Material aus den Spalten; <c>null</c> ohne Angabe.</summary>
    public static HistoryMaterial? Of(string? key, long? width, long? height, string? stock) => key is null ? null : new HistoryMaterial(key, (width ?? 0) / 1000d, height / 1000d, stock);

    /// <summary>Material aus seiner Kennung (Auswertung).</summary>
    public static HistoryMaterial? Parse(string key)
    {
        var parts = key.Split('|', 2);
        var size = parts[0].Split('x');
        return size.Length == 2 && double.TryParse(size[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var width)
            ? new HistoryMaterial(key, width, double.TryParse(size[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var height) ? height : null, parts.Length == 2 ? parts[1] : null)
            : null;
    }

    private static string Text(long micrometers) => (micrometers / 1000m).ToString("0.#", CultureInfo.InvariantCulture);
}
