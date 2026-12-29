// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;

namespace Setzerei.Core.Exchange;

/// <summary>Zustand eines Laufs.</summary>
public enum SyncRunState
{
    /// <summary>Vergleicht die Quelle mit dem Stand hier.</summary>
    Planning,

    /// <summary>Vorschau fertig, wartet auf den Start.</summary>
    Ready,

    /// <summary>Übernimmt.</summary>
    Running,

    /// <summary>Alles erledigt.</summary>
    Done,

    /// <summary>Fertig, aber etwas blieb liegen: gescheitert oder ohne Entscheidung.</summary>
    Partial,

    /// <summary>Abgebrochen, weil die Quelle nicht erreichbar war oder den Schlüssel ablehnt; lässt sich fortsetzen.</summary>
    Failed,

    /// <summary>Von Hand angehalten; lässt sich fortsetzen.</summary>
    Canceled,

    /// <summary>Vorschau, die durch eine neuere oder geänderte Einstellungen überholt ist.</summary>
    Outdated,
}

/// <summary>Was mit einem Gegenstand geschieht.</summary>
public enum SyncAction
{
    /// <summary>Neu anlegen.</summary>
    Add,

    /// <summary>Neue Fassung.</summary>
    Update,

    /// <summary>Umbenennen oder verschieben.</summary>
    Move,

    /// <summary>Bemerkung oder Schlagwörter.</summary>
    Properties,

    /// <summary>Stilllegen.</summary>
    Retire,

    /// <summary>Wieder in Betrieb nehmen.</summary>
    Restore,

    /// <summary>Ist hier schon gleich vorhanden und gehört ab jetzt zum Abgleich.</summary>
    Link,

    /// <summary>Gibt es an der Quelle nicht mehr; hier geschieht nichts.</summary>
    Gone,

    /// <summary>Die Quelle hat die Freigabe zurückgenommen; hier wird die Datei nach Entscheidung stillgelegt.</summary>
    Withdrawn,
}

/// <summary>Warum eine Entscheidung nötig ist.</summary>
public enum SyncConflict
{
    /// <summary>Der Name ist hier schon vergeben, mit anderem Inhalt.</summary>
    NameTaken,

    /// <summary>Seit dem letzten Abgleich hier geändert.</summary>
    LocalChanges,

    /// <summary>Hier gelöscht.</summary>
    DeletedHere,

    /// <summary>Gehört schon zu einer anderen Quelle.</summary>
    OtherSource,

    /// <summary>Verweist auf Drucker oder anderes, dem hier nichts zugeordnet ist.</summary>
    Unmapped,

    /// <summary>Die Quelle bietet eine ältere Fassung an, als sie schon geliefert hat; z. B. nach dem Einspielen einer Sicherung.</summary>
    Older,

    /// <summary>Die Quelle hat die Freigabe zurückgenommen; hier lässt sich die Datei noch drucken.</summary>
    Withdrawn,
}

/// <summary>Entscheidung bei einem Konflikt.</summary>
public enum SyncDecision
{
    /// <summary>Stand der Quelle nehmen; der hiesige bleibt als ältere Fassung.</summary>
    Take,

    /// <summary>Stand hier behalten; für diese Fassung der Quelle nicht wieder fragen.</summary>
    Keep,

    /// <summary>Unter anderem Namen dazulegen.</summary>
    Rename,

    /// <summary>Hier stilllegen; gedruckt wird die Datei dann nicht mehr.</summary>
    Retire,
}

/// <summary>Zustand eines Gegenstands in einem Lauf.</summary>
public enum SyncItemState
{
    /// <summary>Wartet auf Ausführung.</summary>
    Pending,

    /// <summary>Erledigt.</summary>
    Done,

    /// <summary>Wartet auf eine Entscheidung oder Zuordnung.</summary>
    Waiting,

    /// <summary>Nach Entscheidung so gelassen.</summary>
    Kept,

    /// <summary>Gescheitert.</summary>
    Failed,

    /// <summary>Nur eine Meldung.</summary>
    Info,
}

/// <summary>Anlass eines Laufs.</summary>
public enum SyncOccasion
{
    /// <summary>Von Hand, mit Vorschau.</summary>
    Manual,

    /// <summary>Nach Zeitplan.</summary>
    Schedule,
}

/// <summary>Ein Lauf des Abgleichs.</summary>
public sealed record SyncRunItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Quelle.</summary>
    public required NamedRef Source { get; init; }

    /// <summary>Anlass.</summary>
    public required SyncOccasion Occasion { get; init; }

    /// <summary>Zustand.</summary>
    public required SyncRunState State { get; init; }

    /// <summary>Soll angehalten werden.</summary>
    public required bool Canceling { get; init; }

    /// <summary>Ausgelöst von.</summary>
    public PrincipalRef? StartedBy { get; init; }

    /// <summary>Begonnen.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Vergleich fertig.</summary>
    public DateTimeOffset? PlannedAt { get; init; }

    /// <summary>Übernahme begonnen.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>Beendet.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Gegenstände mit einer Änderung.</summary>
    public required int Total { get; init; }

    /// <summary>Erledigt.</summary>
    public required int Done { get; init; }

    /// <summary>Gescheitert.</summary>
    public required int Failed { get; init; }

    /// <summary>Ohne Entscheidung.</summary>
    public required int Waiting { get; init; }

    /// <summary>An der Quelle nicht mehr vorhanden.</summary>
    public required int Gone { get; init; }

    /// <summary>Unverändert.</summary>
    public required int Unchanged { get; init; }

    /// <summary>Zu übertragende Menge in Byte.</summary>
    public required long Bytes { get; init; }

    /// <summary>Warum der Lauf abbrach.</summary>
    public ErrorInfo? Error { get; init; }
}

/// <summary>Ein Gegenstand in einem Lauf.</summary>
public sealed record SyncEntry
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Art.</summary>
    public required ExchangeKind Kind { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Pfad hier.</summary>
    public required string Path { get; init; }

    /// <summary>Was geschieht.</summary>
    public required SyncAction Action { get; init; }

    /// <summary>Alles, was sich ändert.</summary>
    public required IReadOnlyList<SyncAction> Changes { get; init; }

    /// <summary>Warum eine Entscheidung nötig ist.</summary>
    public SyncConflict? Conflict { get; init; }

    /// <summary>Mögliche Entscheidungen.</summary>
    public required IReadOnlyList<SyncDecision> Choices { get; init; }

    /// <summary>Getroffene Entscheidung.</summary>
    public SyncDecision? Decision { get; init; }

    /// <summary>Zustand.</summary>
    public required SyncItemState State { get; init; }

    /// <summary>Fassung an der Quelle.</summary>
    public string? RemoteNumber { get; init; }

    /// <summary>Fassung hier vor dem Abgleich.</summary>
    public string? LocalNumber { get; init; }

    /// <summary>Kennung hier.</summary>
    public string? LocalId { get; init; }

    /// <summary>Größe.</summary>
    public required long Size { get; init; }

    /// <summary>Kommentar der Quelle.</summary>
    public string? Comment { get; init; }

    /// <summary>An der Quelle veröffentlicht von.</summary>
    public string? Publisher { get; init; }

    /// <summary>An der Quelle veröffentlicht.</summary>
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Freigabe an der Quelle zurückgenommen; der Grund steht in <see cref="Comment"/>.</summary>
    public DateTimeOffset? WithdrawnAt { get; init; }

    /// <summary>Freigabe an der Quelle zurückgenommen von.</summary>
    public string? WithdrawnBy { get; init; }

    /// <summary>Verweise ohne Zuordnung.</summary>
    public required IReadOnlyList<FeedUse> Missing { get; init; }

    /// <summary>Warum es scheiterte.</summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Erledigt.</summary>
    public DateTimeOffset? FinishedAt { get; init; }
}

/// <summary>Entscheidung zu einem Gegenstand.</summary>
public sealed record SyncDecisionInput(string Id, SyncDecision? Decision);

/// <summary>Zeile aus <c>exchange_runs</c>.</summary>
internal sealed class RunRow
{
    public string Id { get; set; } = "";
    public string SourceId { get; set; } = "";
    public string SourceName { get; set; } = "";
    public string Occasion { get; set; } = "";
    public string State { get; set; } = "";
    public bool IsOpen { get; set; }
    public bool Cancel { get; set; }
    public string StartedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PlannedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int Total { get; set; }
    public int Done { get; set; }
    public int Failed { get; set; }
    public int Waiting { get; set; }
    public int Gone { get; set; }
    public int Unchanged { get; set; }
    public long Bytes { get; set; }
    public string? Error { get; set; }

    public SyncRunState RunState => EnumText.Parse<SyncRunState>(State);

    public SyncRunItem ToItem() => new()
    {
        Id = Id, Source = new NamedRef(SourceId, SourceName), Occasion = EnumText.Parse<SyncOccasion>(Occasion), State = RunState, Canceling = Cancel && IsOpen && RunState != SyncRunState.Ready, StartedBy = PrincipalRef.FromColumn(StartedBy), CreatedAt = CreatedAt, PlannedAt = PlannedAt,
        StartedAt = StartedAt, FinishedAt = FinishedAt, Total = Total, Done = Done, Failed = Failed, Waiting = Waiting, Gone = Gone, Unchanged = Unchanged, Bytes = Bytes, Error = SetzereiJson.Read<ErrorInfo>(Error),
    };

    public static async Task<RunRow> LoadAsync(DbSession session, string id) => await session.FirstAsync<RunRow>("SELECT * FROM exchange_runs WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
}

/// <summary>Zeile aus <c>exchange_run_items</c>.</summary>
internal sealed class RunItemRow
{
    public string Id { get; set; } = "";
    public string RunId { get; set; } = "";
    public int Position { get; set; }
    public string Kind { get; set; } = "";
    public string RemoteId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Conflict { get; set; }
    public string? Decision { get; set; }
    public string State { get; set; } = "";
    public string? RemoteNumber { get; set; }
    public string? LocalNumber { get; set; }
    public string? LocalId { get; set; }
    public long Size { get; set; }
    public string Data { get; set; } = "{}";
    public string? Error { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    public ExchangeKind ItemKind => EnumText.Parse<ExchangeKind>(Kind);
    public SyncAction ItemAction => EnumText.Parse<SyncAction>(Action);
    public SyncConflict? ItemConflict => EnumText.TryParse<SyncConflict>(Conflict, out var value) ? value : null;
    public SyncDecision? ItemDecision => EnumText.TryParse<SyncDecision>(Decision, out var value) ? value : null;
    public SyncItemData Content => SetzereiJson.Read<SyncItemData>(Data) ?? new SyncItemData();

    /// <summary>Entscheidungen, die zu dem Konflikt passen.</summary>
    public static IReadOnlyList<SyncDecision> ChoicesFor(ExchangeKind kind, SyncConflict? conflict) => conflict switch
    {
        SyncConflict.NameTaken when kind == ExchangeKind.File => [SyncDecision.Take, SyncDecision.Rename, SyncDecision.Keep],
        SyncConflict.NameTaken or SyncConflict.LocalChanges or SyncConflict.DeletedHere or SyncConflict.Older => [SyncDecision.Take, SyncDecision.Keep],
        SyncConflict.Withdrawn => [SyncDecision.Retire, SyncDecision.Keep],
        SyncConflict.OtherSource => [SyncDecision.Rename, SyncDecision.Keep],
        _ => [],
    };

    public SyncEntry ToEntry()
    {
        var content = Content;
        return new SyncEntry
        {
            Id = Id, Kind = ItemKind, Name = Name, Path = Path, Action = ItemAction, Changes = content.Changes, Conflict = ItemConflict, Choices = ChoicesFor(ItemKind, ItemConflict), Decision = ItemDecision, State = EnumText.Parse<SyncItemState>(State),
            RemoteNumber = RemoteNumber, LocalNumber = LocalNumber, LocalId = LocalId, Size = Size, Comment = content.File?.Revision.Comment ?? content.Withdrawal?.Reason, WithdrawnAt = content.Withdrawal?.At, WithdrawnBy = content.Withdrawal?.By, Publisher = content.File?.Revision.Publisher, PublishedAt = content.File?.Revision.PublishedAt,
            Missing = content.Missing, Error = SetzereiJson.Read<ErrorInfo>(Error), FinishedAt = FinishedAt,
        };
    }
}

/// <summary>
/// Alles, was ein Lauf für einen Gegenstand braucht; damit geht es nach einem Neustart ohne neuen Vergleich weiter. Ob die Quelle es noch so
/// anbietet, wird vorher gefragt.
/// </summary>
internal sealed record SyncItemData
{
    /// <summary>Was sich ändert.</summary>
    public IReadOnlyList<SyncAction> Changes { get; init; } = [];

    /// <summary>Datei der Quelle.</summary>
    public FeedFile? File { get; init; }

    /// <summary>Zurückgenommene Freigabe.</summary>
    public FeedWithdrawal? Withdrawal { get; init; }

    /// <summary>Ordner der Quelle.</summary>
    public FeedFolder? Folder { get; init; }

    /// <summary>Weg zum Ordner von oben nach unten, um ihn hier anzulegen.</summary>
    public IReadOnlyList<FeedFolder> Way { get; init; } = [];

    /// <summary>Web-Anwendung, Automatik, Variable oder Verbindung der Quelle.</summary>
    public FeedObject? Object { get; init; }

    /// <summary>Verweise ohne Zuordnung.</summary>
    public IReadOnlyList<FeedUse> Missing { get; init; } = [];

    /// <summary>Stand hier beim Vergleich; ist er beim Übernehmen ein anderer, wird der Gegenstand ausgelassen.</summary>
    public string? Seen { get; init; }
}

/// <summary>Zeile aus <c>exchange_items</c>.</summary>
internal sealed class KnownRow
{
    /// <summary>In <see cref="Ignored"/>, wenn hier trotz zurückgenommener Freigabe weiter gedruckt wird.</summary>
    public const string KeptWithdrawn = "withdrawn:";

    public string SourceId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string RemoteId { get; set; } = "";
    public string RemoteName { get; set; } = "";
    public string? RemoteParent { get; set; }
    public string? RemoteRevision { get; set; }
    public string? RemoteNumber { get; set; }
    public string? RemoteHash { get; set; }
    public bool RemoteRetired { get; set; }
    public string? LocalId { get; set; }
    public string? LocalRevisionId { get; set; }
    public string? LocalHash { get; set; }
    public string? Ignored { get; set; }
    public bool Passage { get; set; }
    public DateTimeOffset? GoneAt { get; set; }

    /// <summary>Wann die Quelle die geholte Fassung veröffentlicht hat.</summary>
    public DateTimeOffset? RemoteAt { get; set; }

    /// <summary>Seit wann die Freigabe an der Quelle zurückgenommen ist.</summary>
    public DateTimeOffset? WithdrawnAt { get; set; }

    /// <summary>Bietet die Quelle eine ältere Fassung an als die zuletzt geholte?</summary>
    public bool IsNewerThan(FeedRevision offered)
    {
        if (RevisionNumber.Parse(RemoteNumber) is { } had && RevisionNumber.Parse(offered.Number) is { } now && had != now) return had.IsAbove(now);
        return RemoteAt is { } at && offered.PublishedAt < at;
    }

    /// <summary>Schreibt den Stand nach dem Abgleich eines Gegenstands.</summary>
    public Task SaveAsync(DbTx tx, long now) => tx.ExecuteAsync(
        """
        INSERT INTO exchange_items (source_id, kind, remote_id, remote_name, remote_parent, remote_revision, remote_number, remote_hash, remote_retired, local_id, local_revision_id, local_hash, ignored, passage, remote_at, withdrawn_at, synced_at)
        VALUES (@SourceId, @Kind, @RemoteId, @RemoteName, @RemoteParent, @RemoteRevision, @RemoteNumber, @RemoteHash, @RemoteRetired, @LocalId, @LocalRevisionId, @LocalHash, @Ignored, @Passage, @RemoteAt, @WithdrawnAt, @now)
        ON CONFLICT (source_id, kind, remote_id) DO UPDATE SET remote_name = excluded.remote_name, remote_parent = excluded.remote_parent, remote_revision = excluded.remote_revision, remote_number = excluded.remote_number,
            remote_hash = excluded.remote_hash, remote_retired = excluded.remote_retired, local_id = excluded.local_id, local_revision_id = excluded.local_revision_id, local_hash = excluded.local_hash, ignored = excluded.ignored,
            passage = excluded.passage, remote_at = excluded.remote_at, withdrawn_at = excluded.withdrawn_at, gone_at = NULL, synced_at = excluded.synced_at
        """,
        new { SourceId, Kind, RemoteId, RemoteName, RemoteParent, RemoteRevision, RemoteNumber, RemoteHash, RemoteRetired = RemoteRetired ? 1 : 0, LocalId, LocalRevisionId, LocalHash, Ignored, Passage = Passage ? 1 : 0, RemoteAt, WithdrawnAt, now });
}

/// <summary>Weckt den Arbeiter des Austauschs.</summary>
internal sealed class ExchangeSignal
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Es gibt etwas zu tun.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // schon bestellt
        }
    }

    /// <summary>Wartet bis zum nächsten Wecken oder Ablauf der Frist.</summary>
    public Task WaitAsync(TimeSpan limit, CancellationToken ct) => _wake.WaitAsync(limit, ct);
}
