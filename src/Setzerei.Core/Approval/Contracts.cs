// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Bedeutung eines Schritts für die Datei.</summary>
public enum ApprovalStatus
{
    /// <summary>In Arbeit: bearbeitbar, für Drucker ohne Entwurfsrecht unsichtbar.</summary>
    InWork,

    /// <summary>Gesperrt: wird geprüft, nicht bearbeitbar.</summary>
    Locked,

    /// <summary>Veröffentlicht: druckbar; Bearbeiten beginnt eine neue Revision im Anfangsschritt.</summary>
    Published,
}

/// <summary>Stand einer Revision im Freigabeablauf.</summary>
/// <param name="WorkflowId">Ablauf.</param>
/// <param name="StepId">Schritt.</param>
/// <param name="StepName">Name des Schritts.</param>
/// <param name="Status">Bedeutung.</param>
/// <param name="Since">Seit wann.</param>
public sealed record ApprovalState(string WorkflowId, string StepId, string StepName, ApprovalStatus Status, DateTimeOffset Since)
{
    /// <summary>Textschlüssel des Namens, solange der Schritt noch heißt wie mitgeliefert.</summary>
    public string? StepNameKey { get; init; }

    /// <summary>Wann der Schritt von selbst wechselt, wenn das geplant ist.</summary>
    public DateTimeOffset? DueAt { get; init; }
}

/// <summary>Eine Revision, wie die Freigabe sie braucht.</summary>
/// <param name="FileId">Datei.</param>
/// <param name="RevisionId">Revision.</param>
/// <param name="FolderId">Ordner der Datei; <c>null</c> ist die Wurzel.</param>
/// <param name="ContentSha256">Prüfsumme des Inhalts; an sie werden Unterschriften gebunden.</param>
/// <param name="AuthorId">Benutzer, der sie angelegt hat (Vier-Augen-Regel).</param>
public sealed record RevisionRef(string FileId, string RevisionId, string? FolderId, string ContentSha256, string? AuthorId);

/// <summary>Datei der Ablage, wie sie mit einer Freigabe festgehalten ist.</summary>
/// <param name="FileId">Datei von damals; <c>null</c>, wenn unter dem Pfad nichts lag.</param>
/// <param name="Name">Ihr Name.</param>
/// <param name="ContentSha256">Prüfsumme des Inhalts; <c>null</c>, wenn es keine veröffentlichte Fassung gab.</param>
/// <param name="Size">Größe des Inhalts.</param>
public sealed record ApprovedFile(string? FileId, string? Name, string? ContentSha256, long Size);

/// <summary>
/// Freigabeabläufe gegenüber Ablage und Druck. Umgesetzt von <c>approval</c>. Solange das Modul fehlt, gibt es keinen Dienst dieser Art:
/// als <c>IApprovalGate? gate = null</c> im Konstruktor annehmen; ohne Dienst gilt „kein Ablauf“.
/// </summary>
public interface IApprovalGate
{
    /// <summary>Geltender Ablauf eines Ordners (eigener oder geerbter); <c>null</c>, wenn dort nichts freigegeben werden muss.</summary>
    Task<string?> WorkflowOfAsync(DbSession session, string? folderId);

    /// <summary>Geltende Abläufe vieler Ordner auf einmal, für den Ordnerbaum; Ordner ohne Ablauf fehlen.</summary>
    async Task<IReadOnlyDictionary<string, string>> WorkflowsAsync(DbSession session, IReadOnlyCollection<string> folderIds)
    {
        var workflows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in folderIds)
        {
            if (await WorkflowOfAsync(session, id) is { } workflow) workflows[id] = workflow;
        }
        return workflows;
    }

    /// <summary>
    /// Die Ablage hat eine Revision angelegt (Hochladen, Einchecken, Zurückholen). Setzt sie in den Anfangsschritt und liefert den Stand;
    /// <c>null</c> ohne Ablauf – dann veröffentlicht die Ablage selbst.
    /// </summary>
    Task<ApprovalState?> RevisionCreatedAsync(DbTx tx, IAccess access, RevisionRef revision);

    /// <summary>Wirft 409, wenn die neueste Revision gerade gesperrt ist und die Datei deshalb nicht bearbeitet, verschoben oder gelöscht werden darf.</summary>
    Task RequireEditableAsync(DbSession session, IAccess access, RevisionRef latest);

    /// <summary>
    /// Wirft 409/403, wenn der Handelnde diese Revision nicht drucken darf. Geprüft bei der Annahme und beim Nachdruck: Veröffentlichte darf
    /// drucken, wer im Ordner drucken darf. Entwürfe druckt niemand, außer die Einstellung <c>approval.general.draftPrints</c> erlaubt
    /// Probedrucke; dann braucht es <see cref="FolderRight.ReadDrafts"/>. Abgelöste und zurückgezogene Revisionen druckt niemand.
    /// </summary>
    Task RequirePrintableAsync(DbSession session, IAccess access, RevisionRef revision);

    /// <summary>
    /// Prüft unmittelbar vor dem Senden noch einmal allein den Stand der Freigabe. Um Personen und Rechte geht es hier nicht mehr: Die
    /// Annahme hat sie geprüft, und der Auftrag gehört inzwischen der Warteschlange. Liefert den Grund, wenn die Revision bei der Annahme
    /// veröffentlicht war und es nicht mehr ist – der Auftrag wird dann mit diesem Fehler angehalten. Als Entwurf angenommene Aufträge
    /// (<see cref="Library.TemplateFile.Published"/> war <c>false</c>) laufen weiter.
    /// </summary>
    /// <param name="session">Sitzung.</param>
    /// <param name="revision">Revision, frisch gelesen mit <see cref="Library.ILibrary.RevisionAsync"/>.</param>
    /// <param name="acceptedAsPublished">Die Revision war bei der Annahme veröffentlicht; der Auftrag merkt sich das.</param>
    Task<ErrorInfo?> WithdrawnAsync(DbSession session, RevisionRef revision, bool acceptedAsPublished);

    /// <summary>Stand mehrerer Revisionen für Listen; Revisionen ohne Ablauf fehlen.</summary>
    Task<IReadOnlyDictionary<string, ApprovalState>> StatesAsync(DbSession session, IReadOnlyCollection<string> revisionIds);

    /// <summary>
    /// Dateien wechseln den Ordner; aufzurufen, solange sie noch im alten stehen. Eine veröffentlichte Revision bleibt veröffentlicht. Gilt am
    /// Ziel ein anderer Ablauf, wäre sie dort ohne dessen Freigabe druckbar; deshalb wirft die Methode dann 409, außer der Handelnde hat am
    /// Ziel <see cref="FolderRight.Manage"/>. Für eine neueste Revision, die nicht veröffentlicht ist, gilt:
    /// <list type="bullet">
    /// <item>Am Ziel gilt ein anderer Ablauf: Sie beginnt dort im Anfangsschritt.</item>
    /// <item>Am Ziel gilt keiner: Ihr Ablauf endet, sie wäre sofort druckbar. Das umginge die Freigabe. Deshalb wirft die Methode 409, außer
    /// der Handelnde hat im bisherigen Ordner <see cref="FolderRight.Manage"/>; dann entfällt der Stand, und die Ablage veröffentlicht die
    /// Revision selbst wie jede andere ohne Ablauf.</item>
    /// <item>Am Ziel gilt derselbe: Nichts ändert sich.</item>
    /// </list>
    /// Liefert die Dateien, deren Stand sich geändert hat.
    /// </summary>
    Task<IReadOnlyList<string>> FilesMovedAsync(DbTx tx, IAccess access, IReadOnlyCollection<string> fileIds, string? targetFolderId);

    /// <summary>
    /// Ein Ordner wird verschoben oder an einen anderen Ort zurückgeholt; aufzurufen, solange er noch am alten hängt. Er und seine Unterordner
    /// behalten ihre eigenen Einstellungen. Weicht eine davon vom Ablauf ab, der am Ziel gilt, entstünde dort ein Bereich ohne dessen Freigabe –
    /// auch wenn der Ordner noch leer ist. Deshalb wirft die Methode dann 409, außer der Handelnde hat am Ziel <see cref="FolderRight.Manage"/>.
    /// </summary>
    Task FolderMovedAsync(DbTx tx, IAccess access, string folderId, string? targetFolderId) => Task.CompletedTask;

    /// <summary>
    /// Ordner wurden kopiert, ihre Dateien noch nicht. Überträgt die eigenen Einstellungen der Vorlagen auf die Kopien. Gilt am Ziel ein Ablauf,
    /// gehen abweichende nur mit, wenn der Handelnde dort <see cref="FolderRight.Manage"/> hat; sonst erbt die Kopie vom Ziel.
    /// </summary>
    /// <param name="tx">Transaktion.</param>
    /// <param name="access">Handelnder.</param>
    /// <param name="copies">Kennung des Ordners → Kennung seiner Kopie.</param>
    /// <param name="targetFolderId">Ordner, in dem die Kopie liegt.</param>
    Task FoldersCopiedAsync(DbTx tx, IAccess access, IReadOnlyDictionary<string, string> copies, string? targetFolderId) => Task.CompletedTask;

    /// <summary>
    /// Wirft 409, wenn eine Kopie dieser Revision im Zielordner ohne Freigabe druckbar wäre: Sie ist nicht veröffentlicht, für ihren Ordner gilt
    /// ein Ablauf und am Ziel keiner. Wie beim Verschieben darf das nur, wer den bisherigen Ordner verwaltet.
    /// </summary>
    Task RequireCopyableAsync(DbSession session, IAccess access, RevisionRef revision, string? targetFolderId) => Task.CompletedTask;

    /// <summary>
    /// Bilder und Daten der Ablage, die mit der Freigabe dieser Revision festgehalten sind, nach dem Pfad, wie er in der Vorlage steht. Gedruckt
    /// wird mit diesen Inhalten, auch wenn die Dateien inzwischen andere haben. <c>null</c>, wenn nichts festgehalten ist: Dann gilt, was jetzt in
    /// der Ablage liegt.
    /// </summary>
    Task<IReadOnlyDictionary<string, ApprovedFile>?> ApprovedFilesAsync(DbSession session, string revisionId) => Task.FromResult<IReadOnlyDictionary<string, ApprovedFile>?>(null);

    /// <summary>Dateien wurden endgültig gelöscht; ihre Stände und Unterschriften gehen, der Systemverlauf bleibt.</summary>
    Task FilesPurgedAsync(DbTx tx, IReadOnlyCollection<string> fileIds);

    /// <summary>Einzelne überholte Entwürfe werden beim Aufräumen gelöscht; nur solche, deren Stand <see cref="ApprovalStatus.InWork"/> ist.</summary>
    Task RevisionsPurgedAsync(DbTx tx, IReadOnlyCollection<string> revisionIds) => Task.CompletedTask;

    /// <summary>
    /// Seit dem Anlegen dieser Revision ist an ihr nichts geschehen: Sie steht im Anfangsschritt, und niemand hat sie weitergegeben, zurückgegeben
    /// oder vorgemerkt. Nur dann darf ein weiteres Speichern derselben Person an ihre Stelle treten.
    /// </summary>
    Task<bool> IsUntouchedAsync(DbSession session, string revisionId) => Task.FromResult(false);
}
