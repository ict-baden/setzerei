// SPDX-License-Identifier: MIT
using Setzerei.Core.Operations;

namespace Setzerei.Core.Approval;

/// <summary>Vier-Augen-Regel eines Übergangs.</summary>
public enum OtherPersonRule
{
    /// <summary>Jeder mit der Rolle.</summary>
    None,

    /// <summary>Nicht, wer den letzten Schritt getan oder die Fassung zuletzt angelegt hat.</summary>
    LastChange,

    /// <summary>Niemand, der in diesem Durchlauf schon beteiligt war, auch nicht mit einem Entwurf seit der letzten Freigabe.</summary>
    WholeRun,
}

/// <summary>Wer eine Mail bekommt, wenn eine Datei einen Schritt erreicht.</summary>
public enum StepNotification
{
    /// <summary>Niemand.</summary>
    None,

    /// <summary>Wer als Nächstes dran ist; bei Rückgabe und Freigabe, wer die Fassung angelegt hat.</summary>
    Next,

    /// <summary>Eine feste Liste.</summary>
    List,
}

/// <summary>Schritt eines Ablaufs.</summary>
public sealed record WorkflowStep
{
    /// <summary>Kennung; beim Anlegen frei gewählt, damit Übergänge darauf zeigen können.</summary>
    public string Id { get; init; } = "";

    /// <summary>Name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Textschlüssel des Namens, solange er unverändert mitgeliefert ist.</summary>
    public string? NameKey { get; init; }

    /// <summary>Bedeutung für die Datei.</summary>
    public ApprovalStatus Status { get; init; }

    /// <summary>Hier beginnt jede neue Fassung.</summary>
    public bool Initial { get; init; }

    /// <summary>Diesen Schritt erreicht nur, wer sich dafür noch einmal anmeldet.</summary>
    public bool Signature { get; init; }

    /// <summary>Was die Unterschrift bedeutet; leer für den Satz der Setzerei.</summary>
    public string? Meaning { get; init; }

    /// <summary>Wer eine Mail bekommt.</summary>
    public StepNotification Notify { get; init; } = StepNotification.Next;

    /// <summary>Empfänger bei <see cref="StepNotification.List"/>.</summary>
    public IReadOnlyList<MailRecipient> Recipients { get; init; } = [];

    /// <summary>Beim Wechsel lassen sich die Empfänger ändern.</summary>
    public bool RecipientsOpen { get; init; }
}

/// <summary>Übergang zwischen zwei Schritten.</summary>
public sealed record WorkflowTransition
{
    /// <summary>Kennung; leer bei neuen.</summary>
    public string Id { get; init; } = "";

    /// <summary>Schritt davor.</summary>
    public string From { get; init; } = "";

    /// <summary>Schritt danach.</summary>
    public string To { get; init; } = "";

    /// <summary>Beschriftung des Knopfs, z. B. „Freigeben“.</summary>
    public string Name { get; init; } = "";

    /// <summary>Textschlüssel des Namens, solange er unverändert mitgeliefert ist.</summary>
    public string? NameKey { get; init; }

    /// <summary>Rollen, die ihn auslösen dürfen. Administratoren dürfen es immer.</summary>
    public IReadOnlyList<string> RoleIds { get; init; } = [];

    /// <summary>Lässt sich für einen Zeitpunkt vormerken.</summary>
    public bool Timed { get; init; }

    /// <summary>Vier-Augen-Regel.</summary>
    public OtherPersonRule OtherPerson { get; init; } = OtherPersonRule.WholeRun;

    /// <summary>Braucht einen Kommentar.</summary>
    public bool CommentRequired { get; init; }
}

/// <summary>Freigabeablauf.</summary>
public sealed record WorkflowItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel des Namens, solange er unverändert mitgeliefert ist; mit <c>.description</c> die Beschreibung.</summary>
    public string? NameKey { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary>Mitgeliefert: lässt sich anpassen, aber nicht löschen.</summary>
    public required bool BuiltIn { get; init; }

    /// <summary>Schritte in ihrer Reihenfolge.</summary>
    public required IReadOnlyList<WorkflowStep> Steps { get; init; }

    /// <summary>Übergänge.</summary>
    public required IReadOnlyList<WorkflowTransition> Transitions { get; init; }

    /// <summary>Ordner, die ihn selbst festlegen, soweit der Handelnde sie sehen darf.</summary>
    public IReadOnlyList<WorkflowFolder> Folders { get; init; } = [];

    /// <summary>Zahl aller Ordner, die ihn selbst festlegen.</summary>
    public int FolderCount { get; init; }

    /// <summary>Dateien, die jetzt in einem Schritt stehen, je Schritt.</summary>
    public IReadOnlyDictionary<string, int> FileCounts { get; init; } = new Dictionary<string, int>();

    /// <summary>Namen der festen Mailempfänger nach Kennung; bei unveränderten mitgelieferten Rollen der Textschlüssel. Gelöschte fehlen.</summary>
    public IReadOnlyDictionary<string, string> RecipientNames { get; init; } = new Dictionary<string, string>();

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Ordner, der einen Ablauf festlegt.</summary>
/// <param name="Id">Kennung; <c>null</c> = die Ablage selbst.</param>
/// <param name="Path">Pfad; leer für die Ablage selbst.</param>
public sealed record WorkflowFolder(string? Id, string Path);

/// <summary>Angaben beim Anlegen und Ändern eines Ablaufs.</summary>
public sealed record WorkflowInput
{
    /// <summary>Name.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Alle Schritte; nur zusammen mit <see cref="Transitions"/>.</summary>
    public Optional<IReadOnlyList<WorkflowStep>?> Steps { get; init; }

    /// <summary>Alle Übergänge.</summary>
    public Optional<IReadOnlyList<WorkflowTransition>?> Transitions { get; init; }

    /// <summary>Wohin Dateien aus einem entfallenden Schritt kommen: bisheriger Schritt → bleibender oder neuer Schritt.</summary>
    public IReadOnlyDictionary<string, string>? Replacements { get; init; }

    /// <summary>Fassung, auf der die Änderung beruht.</summary>
    public int? Version { get; init; }
}

/// <summary>Was mit vorhandenen Dateien geschieht, wenn für ihren Ordner ein anderer Ablauf gilt.</summary>
public enum ExistingFiles
{
    /// <summary>Freigegebene bleiben freigegeben; nur Entwürfe beginnen im Anfangsschritt.</summary>
    Keep,

    /// <summary>Alle beginnen im Anfangsschritt; bis zur Freigabe druckt sie niemand.</summary>
    Restart,
}

/// <summary>Woher ein Ordner seinen Ablauf hat.</summary>
public enum FolderWorkflowMode
{
    /// <summary>Vom Ordner darüber.</summary>
    Inherit,

    /// <summary>Ausdrücklich keiner.</summary>
    None,

    /// <summary>Ein eigener.</summary>
    Own,
}

/// <summary>Ablauf eines Ordners.</summary>
public sealed record FolderWorkflow
{
    /// <summary>Ordner; <c>null</c> = die Ablage selbst.</summary>
    public string? FolderId { get; init; }

    /// <summary>Einstellung am Ordner selbst.</summary>
    public required FolderWorkflowMode Mode { get; init; }

    /// <summary>Geltender Ablauf oder <c>null</c>.</summary>
    public WorkflowName? Workflow { get; init; }

    /// <summary>Was ohne eigene Einstellung gälte.</summary>
    public WorkflowName? Inherited { get; init; }

    /// <summary>Ordner, von dem das Geerbte kommt; <c>null</c>, wenn es nichts zu erben gibt.</summary>
    public WorkflowFolder? InheritedFrom { get; init; }

    /// <summary>Freigaben sind auf diesem Server eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Der Handelnde darf es ändern.</summary>
    public required bool CanChange { get; init; }

    /// <summary>Abläufe zur Auswahl, wenn er es darf.</summary>
    public IReadOnlyList<WorkflowName> Choices { get; init; } = [];
}

/// <summary>Kurzform eines Ablaufs.</summary>
public sealed record WorkflowName(string Id, string Name, string? NameKey)
{
    /// <summary>Stand des Ablaufs; eine Unterschrift nennt ihn, damit sie nur für die Regeln und den Satz gilt, die gezeigt wurden.</summary>
    public int Version { get; init; }
}

/// <summary>Neue Einstellung eines Ordners.</summary>
public sealed record FolderWorkflowInput
{
    /// <summary>Geerbt, keiner oder ein eigener.</summary>
    public FolderWorkflowMode Mode { get; init; }

    /// <summary>Ablauf bei <see cref="FolderWorkflowMode.Own"/>.</summary>
    public string? WorkflowId { get; init; }

    /// <summary>Was mit vorhandenen Dateien geschieht.</summary>
    public ExistingFiles Existing { get; init; }

    /// <summary>Grund für den Systemverlauf.</summary>
    public string? Comment { get; init; }
}

/// <summary>Folgen einer anderen Einstellung, bevor jemand sie trifft.</summary>
/// <param name="Folders">Betroffene Ordner.</param>
/// <param name="Files">Dateien, für die danach ein anderer Ablauf gilt.</param>
/// <param name="Released">Davon jetzt freigegeben: Mit <see cref="ExistingFiles.Restart"/> druckt sie danach niemand mehr.</param>
/// <param name="Drafts">Entwürfe und laufende Prüfungen: Sie beginnen von vorn – oder sind ohne Ablauf sofort druckbar.</param>
public sealed record FolderWorkflowImpact(int Folders, int Files, int Released, int Drafts);

/// <summary>Rolle, die Übergänge auslösen darf.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="NameKey">Textschlüssel des Namens bei unveränderten mitgelieferten Rollen.</param>
/// <param name="Active">Nicht gesperrt.</param>
/// <param name="Members">Wie viele Benutzer und Gruppen sie haben; bei 0 bliebe ein Übergang liegen.</param>
public sealed record WorkflowRole(string Id, string Name, string? NameKey, bool Active, int Members);

/// <summary>Allgemeine Einstellungen (<c>approval.general</c>).</summary>
public sealed record ApprovalSettings
{
    /// <summary>Freigaben gelten. Aus: Neues ist sofort druckbar, auch in Ordnern mit Ablauf; Angefangenes lässt sich zu Ende führen.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Wer Entwürfe sehen darf, darf sie auch zur Probe drucken.</summary>
    public bool DraftPrints { get; init; }
}

/// <summary>Weiterdrucken ohne Verbindung zum Server (<c>approval.offline</c>).</summary>
public sealed record OfflineSettings
{
    /// <summary>Arbeitsplätze dürfen freigegebene Vorlagen für den Notfall aufheben.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>So viele Tage nach dem letzten Abgleich dürfen sie daraus drucken.</summary>
    public int Days { get; init; } = 1;
}
