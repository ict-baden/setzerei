// SPDX-License-Identifier: MIT
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>Weg, auf dem ein Bestand hereinkommt.</summary>
public enum ImportWay
{
    /// <summary>Im Browser hochgeladen, Dateien einzeln oder als ZIP.</summary>
    Upload,

    /// <summary>Freigegebener Ordner oder ein ZIP darin auf dem Server.</summary>
    Folder,
}

/// <summary>Zustand einer Übernahme.</summary>
public enum ImportState
{
    /// <summary>Nimmt Dateien an.</summary>
    Collecting,

    /// <summary>Liest und prüft.</summary>
    Checking,

    /// <summary>Bericht fertig, wartet auf den Start.</summary>
    Ready,

    /// <summary>Übernimmt.</summary>
    Running,

    /// <summary>Alles übernommen.</summary>
    Done,

    /// <summary>Fertig, aber einiges ist gescheitert.</summary>
    Partial,

    /// <summary>Abgebrochen wegen eines Fehlers.</summary>
    Failed,

    /// <summary>Von Hand angehalten; lässt sich fortsetzen.</summary>
    Canceled,
}

/// <summary>Was mit Dateien geschieht, die es am Ziel schon gibt.</summary>
public enum ExistingFiles
{
    /// <summary>Unberührt lassen.</summary>
    Skip,

    /// <summary>Als neue Fassung anfügen.</summary>
    Revise,

    /// <summary>Unter anderem Namen dazulegen.</summary>
    Rename,
}

/// <summary>Art eines Gegenstands im Bestand.</summary>
public enum ImportKind
{
    /// <summary>Datei für die Ablage.</summary>
    File,

    /// <summary>Ältere Fassung einer Datei.</summary>
    Version,

    /// <summary>Drucker aus den Einstellungen von Plakette.</summary>
    Printer,

    /// <summary>Globale Variable.</summary>
    Variable,

    /// <summary>Einstellungen, Variablendatei und Verwaltungsdateien, aus denen die anderen Angaben stammen.</summary>
    Meta,

    /// <summary>Ordner eines Archivs, der leer ist oder eine Bemerkung oder Schlagwörter trägt; die übrigen entstehen mit ihren Dateien.</summary>
    Folder,
}

/// <summary>Schwerster Befund.</summary>
public enum ImportSeverity
{
    /// <summary>Nichts zu beachten.</summary>
    Ok,

    /// <summary>Hinweis, zum Beispiel ein angepasster Pfad.</summary>
    Info,

    /// <summary>Wird übernommen, braucht danach aber Aufmerksamkeit.</summary>
    Warning,

    /// <summary>Kann nicht übernommen werden.</summary>
    Error,
}

/// <summary>Zustand eines Gegenstands.</summary>
public enum ImportItemState
{
    /// <summary>Wird übernommen.</summary>
    Pending,

    /// <summary>Abgewählt.</summary>
    Excluded,

    /// <summary>Geht nicht; der Befund sagt, warum.</summary>
    Refused,

    /// <summary>Erledigt.</summary>
    Done,

    /// <summary>Gescheitert.</summary>
    Failed,
}

/// <summary>Was aus einem Gegenstand wurde.</summary>
public enum ImportOutcome
{
    /// <summary>Neu angelegt.</summary>
    Added,

    /// <summary>Neue Fassung einer vorhandenen Datei.</summary>
    Revised,

    /// <summary>Unter anderem Namen angelegt.</summary>
    Renamed,

    /// <summary>War schon genau so da.</summary>
    Unchanged,

    /// <summary>Vorhandenes blieb unberührt.</summary>
    Skipped,
}

/// <summary>Einstellungen einer Übernahme.</summary>
public sealed record StockOptions
{
    /// <summary>Zielordner; <c>null</c> = oberste Ebene.</summary>
    public string? TargetFolderId { get; init; }

    /// <summary>Umgang mit Vorhandenem.</summary>
    public ExistingFiles Existing { get; init; } = ExistingFiles.Skip;

    /// <summary>Ältere Fassungen mitnehmen, soweit der Bestand sie kennt.</summary>
    public bool Versions { get; init; } = true;

    /// <summary>Drucker anlegen.</summary>
    public bool Printers { get; init; } = true;

    /// <summary>Angelegte Drucker gleich einschalten; sonst druckt vorerst niemand darauf.</summary>
    public bool EnablePrinters { get; init; }

    /// <summary>Globale Variablen anlegen; vorhandene bleiben.</summary>
    public bool Variables { get; init; } = true;
}

/// <summary>Fehlende Datei und wie viele Vorlagen sie brauchen.</summary>
/// <param name="Path">Pfad, wie er in der Vorlage steht.</param>
/// <param name="Templates">Zahl der Vorlagen.</param>
public sealed record MissingFile(string Path, int Templates);

/// <summary>Zusammenfassung der Prüfung.</summary>
public sealed record ImportSummary
{
    /// <summary>Vorlagen.</summary>
    public int Templates { get; init; }

    /// <summary>Übrige Dateien.</summary>
    public int Files { get; init; }

    /// <summary>Ältere Fassungen.</summary>
    public int Versions { get; init; }

    /// <summary>Drucker.</summary>
    public int Printers { get; init; }

    /// <summary>Globale Variablen.</summary>
    public int Variables { get; init; }

    /// <summary>Ordner, die leer sind oder Bemerkung oder Schlagwörter tragen.</summary>
    public int Folders { get; init; }

    /// <summary>Kann nicht übernommen werden.</summary>
    public int Errors { get; init; }

    /// <summary>Braucht Aufmerksamkeit.</summary>
    public int Warnings { get; init; }

    /// <summary>Gibt es am Ziel schon, mit anderem Inhalt.</summary>
    public int Existing { get; init; }

    /// <summary>Gibt es am Ziel schon genau so.</summary>
    public int Same { get; init; }

    /// <summary>Vorlagen, in denen ein Pfad angepasst wird.</summary>
    public int Rewritten { get; init; }

    /// <summary>Server, von dem ein Archiv der Setzerei stammt.</summary>
    public string? Archive { get; init; }

    /// <summary>Gefundene Bibliotheken von Plakette.</summary>
    public IReadOnlyList<string> Libraries { get; init; } = [];

    /// <summary>Es gibt Einstellungen von Plakette.</summary>
    public bool Settings { get; init; }

    /// <summary>Fehlende Bilder und Daten, die häufigsten zuerst.</summary>
    public IReadOnlyList<MissingFile> Missing { get; init; } = [];

    /// <summary>Zahl aller fehlenden Dateien.</summary>
    public int MissingFiles { get; init; }
}

/// <summary>Eine Übernahme.</summary>
public sealed record ImportItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Weg.</summary>
    public required ImportWay Way { get; init; }

    /// <summary>Zustand.</summary>
    public required ImportState State { get; init; }

    /// <summary>Soll angehalten werden.</summary>
    public required bool Canceling { get; init; }

    /// <summary>Ordner auf dem Server.</summary>
    public string? FolderPath { get; init; }

    /// <summary>Einstellungen.</summary>
    public required StockOptions Options { get; init; }

    /// <summary>Pfad des Zielordners; leer = oberste Ebene, <c>null</c> = den Ordner gibt es nicht mehr.</summary>
    public string? TargetPath { get; init; }

    /// <summary>Ergebnis der Prüfung.</summary>
    public ImportSummary? Summary { get; init; }

    /// <summary>Gegenstände.</summary>
    public required int Total { get; init; }

    /// <summary>Davon geprüft oder übernommen.</summary>
    public required int Done { get; init; }

    /// <summary>Gescheitert.</summary>
    public required int Failed { get; init; }

    /// <summary>Unberührt gelassen.</summary>
    public required int Skipped { get; init; }

    /// <summary>Gesammelte Menge in Byte.</summary>
    public required long Bytes { get; init; }

    /// <summary>Dateien, die gar nicht erst angenommen wurden, weil sie zum Betriebssystem gehören, versteckt sind oder keinen gültigen Pfad haben.</summary>
    public required int Ignored { get; init; }

    /// <summary>Ihre Pfade, höchstens die ersten 100.</summary>
    public required IReadOnlyList<string> IgnoredPaths { get; init; }

    /// <summary>Warum sie abbrach.</summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Übernahme begonnen.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>Beendet.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Angepasster Pfad einer Vorlage.</summary>
/// <param name="From">Bisher.</param>
/// <param name="To">Neu.</param>
/// <param name="Certain">Mehr als der Dateiname stimmte überein.</param>
public sealed record PathChange(string From, string To, bool Certain);

/// <summary>Ein Gegenstand einer Übernahme mit seinem Bericht.</summary>
public sealed record ImportEntryItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Art.</summary>
    public required ImportKind Kind { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Pfad im Bestand.</summary>
    public required string Path { get; init; }

    /// <summary>Größe.</summary>
    public required long Size { get; init; }

    /// <summary>Zustand.</summary>
    public required ImportItemState State { get; init; }

    /// <summary>Schwerster Befund.</summary>
    public required ImportSeverity Severity { get; init; }

    /// <summary>Befunde.</summary>
    public required IReadOnlyList<TemplateIssue> Issues { get; init; }

    /// <summary>Angepasste Pfade.</summary>
    public required IReadOnlyList<PathChange> Paths { get; init; }

    /// <summary>Ältere Fassungen.</summary>
    public required int Versions { get; init; }

    /// <summary>Gibt es am Ziel schon: <c>true</c> mit gleichem, <c>false</c> mit anderem Inhalt.</summary>
    public bool? Same { get; init; }

    /// <summary>Was daraus wurde.</summary>
    public ImportOutcome? Outcome { get; init; }

    /// <summary>Kennung hier.</summary>
    public string? LocalId { get; init; }

    /// <summary>Warum es scheiterte.</summary>
    public ErrorInfo? Error { get; init; }
}

/// <summary>Drucker aus den Einstellungen von Plakette.</summary>
internal sealed record StockPrinter
{
    public PrinterKind Kind { get; init; }
    public string Address { get; init; } = "";
    public int Dpi { get; init; }
    public PrinterLanguage Language { get; init; }
    public string? ProfileId { get; init; }
    public string? CertificateSha256 { get; init; }

    /// <summary>Namen der Mitglieder einer Gruppe.</summary>
    public IReadOnlyList<string> Members { get; init; } = [];

    public PrinterGroupMode GroupMode { get; init; }
    public int Heads { get; init; } = 1;
    public double? HeadWidthMm { get; init; }
    public IReadOnlyList<string> Fonts { get; init; } = [];
}

/// <summary>Was ein Gegenstand außer seinem Inhalt mitbringt.</summary>
internal sealed record ImportItemData
{
    public string? Description { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool Retired { get; init; }

    /// <summary>Nummer an der Quelle, lesbar.</summary>
    public string? Number { get; init; }

    public string? Comment { get; init; }
    public string? Author { get; init; }
    public DateTimeOffset? AuthoredAt { get; init; }
    public string? Publisher { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    public IReadOnlyList<OriginApproval> Approvals { get; init; } = [];

    /// <summary>Zahl der älteren Fassungen.</summary>
    public int Versions { get; init; }

    public IReadOnlyList<PathChange> Paths { get; init; } = [];

    public bool? Same { get; init; }

    /// <summary>Ordner aus den Einstellungen von Plakette, in denen es Bilder und Daten sucht.</summary>
    public IReadOnlyList<string> Preferred { get; init; } = [];

    /// <summary>Drucker, wie ihn die Einstellungen beschreiben.</summary>
    public StockPrinter? Printer { get; init; }

    /// <summary>Variable als Datei mit einem Eintrag.</summary>
    public string? Variable { get; init; }
}

/// <summary>Zeile aus <c>exchange_imports</c>.</summary>
internal sealed class ImportRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Way { get; set; } = "";
    public string State { get; set; } = "";
    public bool IsOpen { get; set; }
    public bool Cancel { get; set; }
    public string? OwnerId { get; set; }
    public string? FolderPath { get; set; }
    public string Options { get; set; } = "{}";
    public string? Summary { get; set; }
    public int Total { get; set; }
    public int Done { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public long Bytes { get; set; }
    public int Ignored { get; set; }
    public string? IgnoredPaths { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int Version { get; set; }

    public ImportState ItemState => EnumText.Parse<ImportState>(State);
    public ImportWay ItemWay => EnumText.Parse<ImportWay>(Way);
    public StockOptions Plan => SetzereiJson.Read<StockOptions>(Options) ?? new StockOptions();

    public ImportItem ToItem(LibraryTree tree)
    {
        var plan = Plan;
        return new ImportItem
        {
            Id = Id, Name = Name, Way = ItemWay, State = ItemState, Canceling = Cancel && IsOpen, FolderPath = FolderPath, Options = plan, TargetPath = plan.TargetFolderId is null ? "" : tree.Find(plan.TargetFolderId) is null ? null : tree.PathOf(plan.TargetFolderId),
            Summary = SetzereiJson.Read<ImportSummary>(Summary), Total = Total, Done = Done, Failed = Failed, Skipped = Skipped, Bytes = Bytes, Ignored = Ignored, IgnoredPaths = SetzereiJson.ReadList(IgnoredPaths), Error = SetzereiJson.Read<ErrorInfo>(Error), CreatedAt = CreatedAt, CreatedBy = PrincipalRef.FromColumn(CreatedBy),
            StartedAt = StartedAt, FinishedAt = FinishedAt, Version = Version,
        };
    }

    /// <summary>Bedingung für die eigenen Übernahmen. In <c>owner_id</c> steht auch der Name; er kann sich ändern und zählt nicht.</summary>
    public const string Mine = "SUBSTR(i.owner_id, 1, LENGTH(@owner)) = @owner";

    /// <summary>Wert für <see cref="Mine"/>.</summary>
    public static string OwnerOf(IAccess access) => (access.Actor.ToRef() with { Name = "" }).ToColumn();

    /// <summary>
    /// Übernahme dessen, der sie begonnen hat. Für alle anderen gibt es sie nicht: Der Bericht nennt Pfade und Inhalte aus Ordnern, die sie
    /// vielleicht nicht sehen dürfen, und übernommen wird mit den Rechten dessen, dem sie gehört.
    /// </summary>
    public static async Task<ImportRow> LoadAsync(DbSession session, IAccess access, string id) =>
        await session.FirstAsync<ImportRow>($"SELECT i.* FROM exchange_imports i WHERE i.id = @id AND {Mine}", new { id, owner = OwnerOf(access) }) ?? throw CommonErrors.NotFound.Error();

    /// <summary>Für den Arbeiter; Anfragen gehen über die andere Fassung mit dem Handelnden.</summary>
    public static async Task<ImportRow> LoadAsync(DbSession session, string id) => await session.FirstAsync<ImportRow>("SELECT * FROM exchange_imports WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();

    /// <summary>Meldungen gehen nur an den, dem die Übernahme gehört.</summary>
    public static EventScope ScopeOf(string? ownerColumn) => new() { Permission = Permissions.LibraryImport, PrincipalId = PrincipalRef.FromColumn(ownerColumn)?.Id ?? "" };
}

/// <summary>Zeile aus <c>exchange_import_items</c>.</summary>
internal sealed class ImportItemRow
{
    /// <summary>Arten, die im Bericht stehen und übernommen werden; die übrigen gehören zu einer Datei oder liefern Angaben.</summary>
    public const string Shown = "('folder', 'file', 'printer', 'variable')";

    public string Id { get; set; } = "";
    public string ImportId { get; set; } = "";
    public int Position { get; set; }
    public string Kind { get; set; } = "";
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string? ContentSha256 { get; set; }
    public string State { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Issues { get; set; } = "[]";
    public string Data { get; set; } = "{}";
    public string? Result { get; set; }
    public string? LocalId { get; set; }
    public string? Error { get; set; }

    public ImportKind ItemKind => EnumText.Parse<ImportKind>(Kind);
    public ImportItemState ItemState => EnumText.Parse<ImportItemState>(State);
    public ImportItemData Content => SetzereiJson.Read<ImportItemData>(Data) ?? new ImportItemData();

    /// <summary>Ordner im Bestand; leer für die oberste Ebene.</summary>
    public string Folder => Path.LastIndexOf('/') is var i and > 0 ? Path[..i] : "";

    public ImportEntryItem ToEntry()
    {
        var data = Content;
        return new ImportEntryItem
        {
            Id = Id, Kind = ItemKind, Name = Name, Path = Path, Size = Size, State = ItemState, Severity = EnumText.Parse<ImportSeverity>(Severity), Issues = SetzereiJson.Read<List<TemplateIssue>>(Issues) ?? [], Paths = data.Paths, Versions = data.Versions, Same = data.Same,
            Outcome = EnumText.TryParse<ImportOutcome>(Result, out var outcome) ? outcome : null, LocalId = LocalId, Error = SetzereiJson.Read<ErrorInfo>(Error),
        };
    }

    public Task InsertAsync(DbTx tx) => tx.ExecuteAsync(
        """
        INSERT INTO exchange_import_items (id, import_id, position, kind, path, path_key, name, size, content_sha256, state, severity, issues, data)
        VALUES (@Id, @ImportId, @Position, @Kind, @Path, @key, @Name, @Size, @ContentSha256, @State, @Severity, @Issues, @Data)
        """, new { Id, ImportId, Position, Kind, Path, key = NameKey.Of(Path), Name, Size, ContentSha256, State, Severity, Issues, Data });
}
