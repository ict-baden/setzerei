// SPDX-License-Identifier: MIT
using Setzerei.Core.Library;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Approval;

/// <summary>Welche Aufgaben eine Liste zeigt.</summary>
public enum ApprovalView
{
    /// <summary>Was der Handelnde jetzt entscheiden kann.</summary>
    Mine,

    /// <summary>Eigene Entwürfe, die noch niemandem vorliegen.</summary>
    Drafts,

    /// <summary>Alles mit einem vorgemerkten Wechsel.</summary>
    Scheduled,

    /// <summary>Alle offenen Freigaben, die der Handelnde sehen darf.</summary>
    Open,
}

/// <summary>Möglicher Wechsel an einer Fassung.</summary>
public sealed record TransitionOption
{
    /// <summary>Zielschritt.</summary>
    public required string To { get; init; }

    /// <summary>Beschriftung.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel der Beschriftung.</summary>
    public string? NameKey { get; init; }

    /// <summary>Zielschritt mit Namen.</summary>
    public required StepName Step { get; init; }

    /// <summary>Braucht einen Kommentar.</summary>
    public required bool CommentRequired { get; init; }

    /// <summary>Braucht eine Unterschrift.</summary>
    public required bool Signature { get; init; }

    /// <summary>Bedeutung der Unterschrift; <c>null</c> für den Satz der Setzerei.</summary>
    public string? Meaning { get; init; }

    /// <summary>Lässt sich vormerken.</summary>
    public required bool Timed { get; init; }

    /// <summary>Wer danach eine Mail bekommt.</summary>
    public required StepNotification Notify { get; init; }

    /// <summary>Die Empfänger lassen sich beim Wechsel ändern.</summary>
    public required bool RecipientsOpen { get; init; }

    /// <summary>Grund, warum der Handelnde ihn nicht vornehmen darf.</summary>
    public ErrorInfo? Refusal { get; init; }

    /// <summary>Wechsel, die sich vom Zielschritt aus gleich mit vormerken lassen, z. B. die Rücknahme.</summary>
    public IReadOnlyList<FollowOption> Follow { get; init; } = [];
}

/// <summary>Wechsel, der sich gleich mit vormerken lässt.</summary>
public sealed record FollowOption(string To, string Name, string? NameKey, bool Signature, bool CommentRequired)
{
    /// <summary>Satz, der dabei mit unterschrieben wird; <c>null</c> für den Satz der Setzerei.</summary>
    public string? Meaning { get; init; }

    /// <summary>Zielschritt mit Namen; der Satz der Setzerei nennt ihn.</summary>
    public StepName? Step { get; init; }
}

/// <summary>Schritt in Kurzform.</summary>
public sealed record StepName(string Id, string Name, string? NameKey, ApprovalStatus Status);

/// <summary>Vorgemerkter Wechsel.</summary>
public sealed record ApprovalSchedule
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Beschriftung des Übergangs.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel der Beschriftung.</summary>
    public string? NameKey { get; init; }

    /// <summary>Zielschritt.</summary>
    public required StepName Step { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>Kommentar.</summary>
    public string? Comment { get; init; }

    /// <summary>Vorgemerkt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Der Handelnde darf ihn streichen.</summary>
    public required bool CanCancel { get; init; }
}

/// <summary>Stand einer Fassung in ihrem Ablauf.</summary>
public sealed record RevisionApproval
{
    /// <summary>Fassung.</summary>
    public required string RevisionId { get; init; }

    /// <summary>Nummer der Fassung.</summary>
    public required string Revision { get; init; }

    /// <summary>Ablauf.</summary>
    public required WorkflowName Workflow { get; init; }

    /// <summary>Alle Schritte des Ablaufs, für die Anzeige des Fortschritts.</summary>
    public required IReadOnlyList<StepName> Steps { get; init; }

    /// <summary>Jetziger Schritt.</summary>
    public required StepName Step { get; init; }

    /// <summary>Seit wann.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>Wer sie dorthin gebracht hat.</summary>
    public PrincipalRef? ChangedBy { get; init; }

    /// <summary>Kommentar dazu.</summary>
    public string? Comment { get; init; }

    /// <summary>Wer die Fassung angelegt hat.</summary>
    public PrincipalRef? Author { get; init; }

    /// <summary>Mögliche Wechsel.</summary>
    public required IReadOnlyList<TransitionOption> Transitions { get; init; }

    /// <summary>Vorgemerkte Wechsel.</summary>
    public required IReadOnlyList<ApprovalSchedule> Schedules { get; init; }

    /// <summary>Wer den Vorgang voranbringen kann; nur für gesperrte Schritte, höchstens zwanzig.</summary>
    public IReadOnlyList<NamedRef> Next { get; init; } = [];
}

/// <summary>Eintrag im Verlauf der Freigabe.</summary>
public sealed record ApprovalHistoryItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Fassung.</summary>
    public required string RevisionId { get; init; }

    /// <summary>Nummer der Fassung zu diesem Zeitpunkt.</summary>
    public required string Revision { get; init; }

    /// <summary>Was geschehen ist.</summary>
    public required ApprovalEventKind Kind { get; init; }

    /// <summary>Wann.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Wer.</summary>
    public PrincipalRef? By { get; init; }

    /// <summary>Ablauf.</summary>
    public HistoryName? Workflow { get; init; }

    /// <summary>Schritt davor.</summary>
    public HistoryName? From { get; init; }

    /// <summary>Schritt danach.</summary>
    public HistoryName? To { get; init; }

    /// <summary>Bedeutung des Schritts danach.</summary>
    public ApprovalStatus? ToStatus { get; init; }

    /// <summary>Beschriftung des Übergangs.</summary>
    public HistoryName? Action { get; init; }

    /// <summary>Kommentar.</summary>
    public string? Comment { get; init; }

    /// <summary>Vorgemerkte Zeit.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>Deutlich nach dieser Zeit ausgeführt, weil der Server nicht lief.</summary>
    public bool Late { get; init; }

    /// <summary>Vorgemerkt von.</summary>
    public PrincipalRef? PlannedBy { get; init; }

    /// <summary>Unterschrift.</summary>
    public ApprovalSignature? Signature { get; init; }

    /// <summary>Textschlüssel des Grundes, wenn der Server etwas Vorgemerktes gestrichen hat.</summary>
    public string? Reason { get; init; }
}

/// <summary>Name von damals; mitgelieferte mit Textschlüssel.</summary>
public sealed record HistoryName(string Name, string? NameKey);

/// <summary>Freigabe einer Datei.</summary>
public sealed record FileApproval
{
    /// <summary>Datei.</summary>
    public required string FileId { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Pfad.</summary>
    public required string Path { get; init; }

    /// <summary>Art der Datei.</summary>
    public required LibraryFileKind Kind { get; init; }

    /// <summary>Für den Ordner gilt ein Ablauf.</summary>
    public required bool Required { get; init; }

    /// <summary>Neueste Fassung, solange sie nicht freigegeben ist.</summary>
    public RevisionApproval? Draft { get; init; }

    /// <summary>Freigegebene Fassung.</summary>
    public RevisionApproval? Released { get; init; }

    /// <summary>Verlauf, neuester Eintrag zuerst.</summary>
    public required IReadOnlyList<ApprovalHistoryItem> History { get; init; }
}

/// <summary>Zeile der Aufgabenliste.</summary>
public sealed record ApprovalTask
{
    /// <summary>Fassung; die Kennung der Aufgabe.</summary>
    public required string RevisionId { get; init; }

    /// <summary>Datei.</summary>
    public required string FileId { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Pfad.</summary>
    public required string Path { get; init; }

    /// <summary>Art der Datei.</summary>
    public required LibraryFileKind Kind { get; init; }

    /// <summary>Nummer der Fassung.</summary>
    public required string Revision { get; init; }

    /// <summary>Prüfsumme des Inhalts, für Vorschaubilder.</summary>
    public required string ContentSha256 { get; init; }

    /// <summary>Freigegebene Fassung, gegen die zu vergleichen ist.</summary>
    public string? ReleasedRevision { get; init; }

    /// <summary>Ablauf.</summary>
    public required WorkflowName Workflow { get; init; }

    /// <summary>Schritt.</summary>
    public required StepName Step { get; init; }

    /// <summary>Im Schritt seit.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>Wer sie dorthin gebracht hat.</summary>
    public PrincipalRef? ChangedBy { get; init; }

    /// <summary>Kommentar dazu.</summary>
    public string? Comment { get; init; }

    /// <summary>Bemerkung zur Fassung.</summary>
    public string? RevisionComment { get; init; }

    /// <summary>Wer die Fassung angelegt hat.</summary>
    public PrincipalRef? Author { get; init; }

    /// <summary>Nächster vorgemerkter Wechsel.</summary>
    public ApprovalSchedule? Schedule { get; init; }

    /// <summary>Wechsel, die der Handelnde vornehmen darf.</summary>
    public required IReadOnlyList<TransitionOption> Transitions { get; init; }

    /// <summary>Wechsel, die der Ablauf hier vorsieht, der Handelnde aber nicht vornehmen darf, mit dem Grund.</summary>
    public IReadOnlyList<TransitionOption> Refused { get; init; } = [];
}

/// <summary>Zahlen für Übersicht und Menü.</summary>
/// <param name="Mine">Wartet auf den Handelnden.</param>
/// <param name="Drafts">Eigene Entwürfe.</param>
/// <param name="Scheduled">Vorgemerkte Wechsel.</param>
/// <param name="Open">Alle sichtbaren offenen Freigaben.</param>
/// <param name="OldestSince">Am längsten wartet etwas seit.</param>
public sealed record ApprovalSummary(int Mine, int Drafts, int Scheduled, int Open, DateTimeOffset? OldestSince);

/// <summary>Eine Fassung, wie sie der Handelnde vor sich hatte, als er entschied.</summary>
/// <param name="FileId">Datei.</param>
/// <param name="RevisionId">Fassung.</param>
/// <param name="StepId">Schritt, in dem sie stand.</param>
public sealed record StepChangeItem(string FileId, string RevisionId, string StepId)
{
    /// <summary>
    /// Kennzahl der gezeigten Bilder und Daten (<see cref="RevisionFiles.Stamp"/>). Hat sie sich geändert, wird nicht freigegeben; ohne Angabe
    /// gilt, was beim Entscheiden in der Ablage liegt.
    /// </summary>
    public string? FilesStamp { get; init; }
}

/// <summary>Später folgender Wechsel.</summary>
/// <param name="To">Zielschritt.</param>
/// <param name="DueAt">Zeitpunkt.</param>
public sealed record StepChangeFollow(string To, DateTimeOffset DueAt);

/// <summary>Wechsel einer oder mehrerer Fassungen desselben Schritts.</summary>
public sealed record StepChangeInput
{
    /// <summary>Fassungen.</summary>
    public IReadOnlyList<StepChangeItem> Items { get; init; } = [];

    /// <summary>Zielschritt.</summary>
    public string To { get; init; } = "";

    /// <summary>Kommentar.</summary>
    public string? Comment { get; init; }

    /// <summary>Erst zu diesem Zeitpunkt; leer für sofort.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>Was danach zu welcher Zeit folgt, z. B. die Rücknahme.</summary>
    public IReadOnlyList<StepChangeFollow> Follow { get; init; } = [];

    /// <summary>Empfänger der Mail statt der eingestellten; leer = wie eingestellt.</summary>
    public IReadOnlyList<MailRecipient>? Recipients { get; init; }

    /// <summary>Kennwort für die Unterschrift.</summary>
    public string? Password { get; init; }

    /// <summary>
    /// Stand des Ablaufs, dessen Regeln und Satz der Handelnde vor sich hatte (<see cref="WorkflowName.Version"/>). Für eine Unterschrift Pflicht:
    /// Sie gilt nur für den Satz, der dabei zu lesen war.
    /// </summary>
    public int? WorkflowVersion { get; init; }
}

/// <summary>Bilder und Daten aus der Ablage, die eine Fassung mitbringt.</summary>
public sealed record RevisionFiles
{
    /// <summary>Seit wann sie mit der Freigabe festgehalten sind; leer, solange beim Freigeben noch gilt, was dann in der Ablage liegt.</summary>
    public DateTimeOffset? FixedAt { get; init; }

    /// <summary>Kennzahl dessen, was jetzt in der Ablage liegt; beim Freigeben als <see cref="StepChangeItem.FilesStamp"/> mitgeben.</summary>
    public required string Stamp { get; init; }

    /// <summary>Dateien mit festem Pfad.</summary>
    public required IReadOnlyList<RevisionFile> Files { get; init; }

    /// <summary>Pfade, die erst beim Drucken aus Werten entstehen. Welche Datei sie treffen, steht vorher nicht fest; die Freigabe umfasst sie nicht.</summary>
    public required IReadOnlyList<RevisionValuePath> ValuePaths { get; init; }

    /// <summary>Datenverbindungen, deren Inhalt die Freigabe nicht umfasst.</summary>
    public required IReadOnlyList<string> Connections { get; init; }
}

/// <summary>Eine Datei, die eine Fassung mitbringt.</summary>
public sealed record RevisionFile
{
    /// <summary>Pfad, wie er in der Vorlage steht.</summary>
    public required string Path { get; init; }

    /// <summary>Datei, wenn der Handelnde sie sehen darf.</summary>
    public string? FileId { get; init; }

    /// <summary>Festgehaltene Fassung; <c>null</c>, solange nichts festgehalten ist oder die Datei damals fehlte.</summary>
    public string? Fixed { get; init; }

    /// <summary>Veröffentlichte Fassung, die jetzt in der Ablage liegt; <c>null</c>, wenn sie fehlt.</summary>
    public string? Current { get; init; }

    /// <summary>Neuere Fassung, die selbst noch nicht freigegeben ist und deshalb nicht gedruckt wird.</summary>
    public string? Draft { get; init; }

    /// <summary>In der Ablage liegt inzwischen anderer Inhalt als der festgehaltene.</summary>
    public required bool Changed { get; init; }

    /// <summary>Für ihren Ordner gilt selbst ein Ablauf.</summary>
    public required bool Governed { get; init; }
}

/// <summary>Pfad aus Werten.</summary>
/// <param name="Path">Wie er in der Vorlage steht.</param>
/// <param name="Governed">Für den Ordner, in dem er beginnt, gilt ein Ablauf.</param>
public sealed record RevisionValuePath(string Path, bool Governed);

/// <summary>Vorlage, die ein Arbeitsplatz für den Druck ohne Verbindung aufheben darf.</summary>
/// <param name="FileId">Datei.</param>
/// <param name="Path">Pfad.</param>
/// <param name="RevisionId">Freigegebene Fassung.</param>
/// <param name="Revision">Ihre Nummer.</param>
/// <param name="ContentSha256">Prüfsumme des Inhalts.</param>
/// <param name="ValidUntil">Bis dahin darf ohne neue Verbindung daraus gedruckt werden.</param>
public sealed record OfflineTemplate(string FileId, string Path, string RevisionId, string Revision, string ContentSha256, DateTimeOffset ValidUntil);

/// <summary>Seite der Vorlagen zum Aufheben.</summary>
/// <param name="Enabled">Drucken ohne Verbindung ist erlaubt; sonst ist die Liste leer und Aufgehobenes zu löschen.</param>
/// <param name="Items">Vorlagen.</param>
/// <param name="Next">Zeiger auf die nächste Seite.</param>
public sealed record OfflineTemplates(bool Enabled, IReadOnlyList<OfflineTemplate> Items, string? Next);
